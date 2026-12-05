"""Verify the complete fixed panel and rebuild all floor, act and full-run pick counts."""
import argparse
import csv
import gzip
import hashlib
import json
from collections import Counter, defaultdict
from math import sqrt
from pathlib import Path

import numpy as np

from tickets import GAME, LIMIT, ROLES, seed

ROOT=Path(__file__).resolve().parents[2]
SP=ROOT/'spirenet'
REPS=1000

def check(ok, why):
    if not ok:
        raise ValueError(why)

def digest(file):
    with file.open('rb') as stream:
        return hashlib.file_digest(stream,'sha256').hexdigest()

def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))

def compact(obj):
    return json.dumps(obj,ensure_ascii=False,separators=(',',':'),allow_nan=False).encode()

def inputs():
    vocab=read(SP/'vocab.json')['categories']['card']['entries']
    catalog=read(SP/'catalog.table')['categories']['card']
    cards={vocab[int(i)]:entries[0] for i,entries in catalog.items() if entries}
    pools={role:sorted(k for k,v in cards.items() if v.get('character')==role and
           v['rarity'] in {'Common','Uncommon','Rare'} and v['multiplayer_constraint']!='MultiplayerOnly') for role in ROLES}
    hashes={}
    for line in (SP/'models/SHA256SUMS').read_text().splitlines():
        sha,name=line.split()
        role=name.split('-')[0]
        check(role not in hashes and sha==digest(SP/'models'/name),name)
        hashes[role]=sha
    check(set(hashes)==set(ROLES) and all(pools.values()),'six models and card pools required')
    return cards,pools,hashes

# Same game-cluster intervals as the previous dataset. Zero-offer games participate in the bootstrap.

def interval(hist,ngames,scope,label):
    total=sum(a*g for (a,k),g in hist.items());selected=sum(k*g for (a,k),g in hist.items())
    n=sum(hist.values());p=selected/total
    # Score bounds remain informative for a card never picked (or always picked). Where offers
    # repeat inside a run, estimate overdispersion from game-level paired counts.
    residual=sum((k-p*a)**2*g for (a,k),g in hist.items())
    var=residual/max(total*total,1)*ngames/max(ngames-1,1)
    neff=min(total,p*(1-p)/var) if var>0 and 0<p<1 else n
    z=1.95996398454
    center=(p+z*z/(2*neff))/(1+z*z/neff)
    half=z*sqrt(p*(1-p)/neff+z*z/(4*neff**2))/(1+z*z/neff)
    lo=max(0.,center-half);hi=min(1.,center+half)
    if not scope.startswith("floor:") and n>=2:
        # For marginal card intervals, games with equal (offers, picks) are interchangeable.
        # A multinomial draw over that histogram is an exact ordinary game bootstrap.
        bins=sorted(hist);freq=[hist[b] for b in bins]
        if ngames>n:bins.append((0,0));freq.append(ngames-n)
        rng=np.random.default_rng(int.from_bytes(hashlib.sha256(label.encode()).digest()[:8],"little"))
        samples=rng.multinomial(ngames,np.asarray(freq,dtype="f8")/ngames,size=REPS)
        res=samples@np.asarray(bins,dtype=np.int64)
        valid=res[:,0]>0
        if np.any(valid):
            low,high=np.quantile(res[valid,1]/res[valid,0],[.025,.975])
            lo=min(lo,low);hi=max(hi,high)
    return dict(lo=round(float(lo),7),hi=round(float(hi),7),offering_games=n)

def summarize(folder,role,cards,pool,sha,panel,partial):
    receipts={p.stem:p.read_text().strip() for p in folder.glob('*.started')}
    expected={f'{i:04}':seed(role,i)[0] for i in range(LIMIT)}
    check(receipts.items()<=expected.items(),f'unexpected ticket for {role}')
    files=sorted(folder.glob('*.json.gz'))
    check(partial or (receipts==expected and len(files)==LIMIT),f'{role} incomplete')
    totals=defaultdict(Counter)
    floors=Counter()
    hist=defaultdict(Counter)
    reasons=Counter()
    audit=Counter()
    wins=0
    for path in files:
        g=json.loads(gzip.decompress(path.read_bytes()))
        i=g['index']
        name=seed(role,i)[0]
        check(path.name==f'{i:04}.json.gz' and receipts.get(f'{i:04}')==name==g['seed'],path)
        check((g['role'],g['game'],g['sha256'],g['ascension'],g['flags'])==(role,GAME,sha,10,134216475),path)
        check((g['result'],g['reason']) in {('WIN','WIN'),('LOSS','DEATH'),('LOSS','COMBAT_TURN_CAP')} and
              g['steps']>0 and 1<=g['act']<=3,path)
        wins+=g['result']=='WIN'
        reasons[g['reason']]+=1
        panel.append([role,i,name,digest(path)])
        audit.update(g['audit'])
        audit['unopened']+=g['unopened']
        per_game=defaultdict(Counter)
        for number,o in enumerate(g['offers'],1):
            a,f=o['act'],o['floor']
            check(o['number']==number and 1<=a<=3 and 1<=f<=g['floor'] and
                  o['room'] in ('Monster','Elite','Boss'),path)
            if not o['resolved'] or o['reason'] or o['reroll']:
                audit['unresolved']+=1
                continue
            shown={v[4] for v in o['views']}
            taken={v[4] for v in o['views'] if v[6]}
            check(shown and shown==set(o['current']) and taken==set(o['picked']) and shown<=cards.keys(),path)
            floors[a,f]+=1
            if not taken:audit['skipped']+=1
            for card in shown.intersection(pool):
                k=int(card in taken)
                totals[a,f][card,0]+=1
                totals[a,f][card,1]+=k
                for scope in ('all',f'act:{a}',f'floor:{f}'):
                    per_game[scope,card]['a']+=1
                    per_game[scope,card]['k']+=k
        for key,c in per_game.items():
            hist[key][c['a'],c['k']]+=1
    n=len(files)
    counts=[dict(act=a,floor=f,rewards=num,cards=[
        dict(id=c,offered=totals[a,f][c,0],picked=totals[a,f][c,1]) for c in pool if totals[a,f][c,0]
    ]) for (a,f),num in sorted(floors.items())]
    intervals=[dict(scope=s,id=c,**interval(h,n,s,role+'/'+s+'/'+c)) for (s,c),h in sorted(hist.items())]
    print(role,len(receipts),'started',n,'complete',wins,'wins',sum(floors.values()),'rewards',dict(reasons))
    check(partial or (len(counts)>0 and {a for a,f in floors}=={1,2,3}),role)
    return dict(id=role,source='SpireNet',model_version='v2.2',model_sha256=sha,games=n,wins=wins,terminal_reasons=dict(reasons),
                rewards=sum(floors.values()),normal_pool_ids=pool,floors=counts,intervals=intervals),dict(reasons=reasons,audit=audit)

def export_csv(path,characters):
    with path.open('w',encoding='utf-8-sig',newline='') as stream:
        writer=csv.writer(stream)
        writer.writerow(['角色','范围','卡牌ID','出现次数','抓取次数','抓取率'])
        for r in characters:
            counts=defaultdict(Counter)
            for f in r['floors']:
                for c in f['cards']:
                    for scope in ('全局',f"第{f['act']}幕",f"第{f['floor']}层"):
                        counts[scope][c['id'],0]+=c['offered']
                        counts[scope][c['id'],1]+=c['picked']
            for scope in ['全局','第1幕','第2幕','第3幕']+[f'第{n}层' for n in sorted({f['floor'] for f in r['floors']})]:
                for c in r['normal_pool_ids']:
                    a,k=counts[scope][c,0],counts[scope][c,1]
                    writer.writerow([r['id'],scope,c,a,k,f'{k/a:.2%}' if a else ''])

def build(root,out,partial=False):
    check(not ({p.name for p in root.iterdir() if p.is_dir()}-set(ROLES)),'unknown role')
    cards,pools,hashes=inputs()
    panel=[];characters=[];audit={}
    for role in ROLES:
        data,audit[role]=summarize(root/role,role,cards,pools[role],hashes[role],panel,partial)
        characters.append(data)
    check(len({r[2] for r in panel})==len(panel),'duplicate seeds')
    if partial:return
    check(len(panel)==LIMIT*len(ROLES),'wrong panel size')
    out.mkdir(exist_ok=True,parents=True)
    manifest=out/'panel.json'
    manifest.write_bytes(compact(panel))
    payload=dict(schema=1,game_version='v0.114.0',game_sha256=GAME,ascension=10,characters=characters,
                 count_unit='distinct stable Card ID per shown normal reward group',bootstrap_replicates=REPS,
                 interval_method='all/act: envelope of whole-game bootstrap percentile and cluster-adjusted score; floor: cluster-adjusted score',
                 selected_new_games_per_character=LIMIT,selection_sha256=digest(manifest))
    (out/'audit.json').write_bytes(compact(audit))
    export_csv(out/'card-picks-v2.2.csv',characters)
    dest=out/'card-picks-v1.json.gz'
    tmp=dest.with_suffix('.tmp')
    tmp.write_bytes(gzip.compress(compact(payload),compresslevel=9,mtime=0))
    check(json.loads(gzip.decompress(tmp.read_bytes()))==payload,'round trip')
    tmp.replace(dest)

if __name__=='__main__':
    p=argparse.ArgumentParser()
    p.add_argument('results',type=Path)
    p.add_argument('output',type=Path)
    p.add_argument('--audit-only',action='store_true',help='check partial results without writing any table')
    a=p.parse_args()
    build(a.results,a.output,a.audit_only)
