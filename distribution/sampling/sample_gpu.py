"""Run from a single shared working directory on the rental. Never retry an issued RESET."""
import argparse, dataclasses, gzip, json, os, selectors, subprocess, time
from pathlib import Path
from tickets import GAME, ROLES, LIMIT, reserve
import torch
from policy import Policy, WEIGHTS
from spire.proto import ResetCmd, encode_reset, encode_step, encode_quit, read_message, parse_frame
from spire.model import batch_fast_flags_from_encoded
from spire.tokenize import batch_to
from spire.schema import Result, G, TerminalReason
from offers import Tracker, sha, read

root=Path(__file__).resolve().parent
os.chdir(root)
ledger=root/'results'
cats=read('vocab.json')['categories']
flags=134216475

class Slot:
    def __init__(self):
        self.p=subprocess.Popen(['dotnet','host/SpireHost.dll','--serve','--game-dir',str(root/'game'),
                                 '--vocab-dir',str(root/'host/vocab')],stdin=subprocess.PIPE,stdout=subprocess.PIPE)
    def send(self,data):
        self.p.stdin.write(data)
        self.p.stdin.flush()
    def start(self,role,i,net,receipt):
        self.i=i
        self.steps=0
        self.history=Tracker(cats)
        self.rules=net.rules.fork()
        self.key,n=receipt
        self.send(encode_reset(ResetCmd((net.character,),ascension=10,seed=n,flags=flags)))
    def finish(self,role,frame,digest):
        outcome=Result(frame.result).name
        reason=TerminalReason(int(frame.gvals[G.TERMINAL_REASON])).name
        if outcome not in ('WIN','LOSS') or not self.steps:
            raise RuntimeError((self.key,outcome,reason))
        t=self.history
        record=dict(role=role,seed=self.key,index=self.i,sha256=digest,game=GAME,ascension=10,flags=flags,
                    result=outcome,reason=reason,steps=self.steps,act=t.act,floor=t.floor,
                    audit=dict(t.audit),unopened=len(t.unopened),
                    offers=[dataclasses.asdict(v) for v in t.groups.values()])
        path=ledger/role/f'{self.i:04}.json.gz'
        temp=path.with_suffix('.writing')
        temp.write_bytes(gzip.compress(json.dumps(record,separators=(',',':')).encode(),1))
        temp.replace(path)
    def stop(self):
        try:
            self.send(encode_quit())
            self.p.wait(timeout=3)
        except Exception:
            self.p.kill()

@torch.inference_mode()
def play(role,slots,ids):
    net=Policy(role,optimized=False)
    net.net.cuda()
    ids_table=net.net.ids.weight
    net.net._inference_table=torch.cat([ids_table,net.net.static(ids_table)])
    digest=sha(root/'models'/WEIGHTS[role])
    pending=iter(ids)
    sel=selectors.DefaultSelector()
    done=steps=0
    last=time.time()
    def issue(slot):
        for i in pending:
            receipt=reserve(ledger,role,i)
            if receipt is None: continue
            slot.start(role,i,net,receipt)
            sel.register(slot.p.stdout,selectors.EVENT_READ,slot)
            return
    for slot in slots: issue(slot)
    while sel.get_map():
        ready=sel.select(120)
        if not ready: raise TimeoutError('no host output')
        # Allow the simulation processes to finish short actions and coalesce GPU work.
        if len(ready)<len(sel.get_map())*.8:
            time.sleep(.003)
            ready=sel.select(0)
        batch=[]
        for key,_ in ready:
            slot=key.data
            try:
                f=parse_frame(read_message(slot.p.stdout))
                if f.is_error: raise RuntimeError((slot.key,'host error',f.error_code))
            except Exception as exc:
                # Preserve every spent ticket, even if a host exits early. Other games can continue.
                print("HOST_FAILED",role,slot.i,slot.key,repr(exc),flush=True)
                sel.unregister(slot.p.stdout)
                continue
            if (f.vocab_hash,f.catalog_hash)!=net.hashes: raise ValueError('catalog mismatch')
            if f.is_terminal:
                sel.unregister(slot.p.stdout)
                slot.finish(role,f,digest)
                done+=1
                issue(slot)
            elif f.is_obs and f.n_actions: batch.append((slot,f))
            else: raise ValueError('invalid host observation')
        if not batch: continue
        enc=net.tokenizer.encode_batch([f for slot,f in batch])
        for k,(slot,f) in enumerate(batch): slot.rules.observe(f,enc.sample(k))
        packed=batch_to(net.tokenizer.collate_encoded(enc),'cuda',True)
        fast=batch_fast_flags_from_encoded(enc,0,len(batch),net.tokenizer.layout)
        logits=net.net(packed,flags=fast)['logits'].float().cpu().numpy()
        for (slot,f),row in zip(batch,logits,strict=True):
            action=int(row[:f.n_actions].argmax())
            if not (-1e20 < row[action] < 1e20): raise ValueError('invalid logits')
            slot.rules.record(f,action)
            slot.history.observe(f,action)
            slot.steps+=1
            slot.send(encode_step(f.step_id,action))
        steps+=len(batch)
        if time.time()-last>20:
            print(role,'completed',done,'decisions',steps,'batch',len(batch),flush=True)
            last=time.time()
    sel.close()
    print(role,'worker finished',done,steps,flush=True)

def main():
    ap=argparse.ArgumentParser()
    ap.add_argument('role',choices=ROLES)
    ap.add_argument('--start',type=int,default=0)
    ap.add_argument('--end',type=int,default=LIMIT)
    ap.add_argument('--slots',type=int,default=32)
    a=ap.parse_args()
    if not 0<=a.start<a.end<=LIMIT or not 1<=a.slots<=96: raise ValueError('quota')
    if sha('game/sts2.dll')!=GAME: raise ValueError('game version')
    torch.set_num_threads(1)
    torch.backends.cuda.matmul.allow_tf32=True
    slots=[]
    try:
        for _ in range(min(a.slots,a.end-a.start)): slots.append(Slot())
        play(a.role,slots,range(a.start,a.end))
    finally:
        for slot in slots: slot.stop()
if __name__=='__main__':main()
