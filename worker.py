"""Local CPU inference for the in-game advisor over private pipes."""
import base64
import json
import os
import sys
import traceback
from time import perf_counter
from contextlib import redirect_stdout
from pathlib import Path

MOD = Path(__file__).resolve().parent
ROOT = Path(sys.executable).resolve().parents[2 if sys.platform == "darwin" else 1]
sys.path.insert(0, str(MOD))
sys.path.insert(0, str(ROOT / "policy"))
sys.path.insert(0, str(MOD / "spirenet"))
# Return worker threads to sleep as soon as a decision is complete.
os.environ.setdefault("OMP_WAIT_POLICY", "PASSIVE")
os.environ.setdefault("KMP_BLOCKTIME", "0")
import numpy as np
import torch

MODELS = {
    "IRONCLAD": ("ironclad_ema_v24782.pt", 28),
    "SILENT": ("silent_ema_v26428.pt", 23),
    "DEFECT": ("student_e_v165018.pt", 19),
    "REGENT": ("regent_student_e8.pt", 20),
    "NECROBINDER": ("necrobinder_raw_v25875.pt", 28),
    "FOOL": ("fool_ema_v24181.pt", 27),
}

def load(character, path):
    from sts2rl.catalog import Catalog
    from sts2rl.model import PolicyValueNet, ModelConfig, load_state, zero_new_vocab
    filename, _ = MODELS[character]
    blob = torch.load(Path(path) if path else MOD / "models" / filename, map_location="cpu", weights_only=True)
    if blob.get("format") != "sts2-defect-rl/ckpt-1" or blob.get("obs_format") != MODELS[character][1]:
        raise ValueError("Incompatible checkpoint format for " + character)
    role = blob["config"].get("character")
    if role and role.upper() != character:
        raise ValueError("Checkpoint character mismatch: " + role)
    net = PolicyValueNet(ModelConfig(**blob["config"]["model"])).eval()
    load_state(net, blob["state"], blob.get("content_names"))
    old_n = blob.get("vocab_n") or 1873
    vocab_n = Catalog().vocab_size
    if old_n < vocab_n:
        with torch.no_grad():
            zero_new_vocab(net, old_n, vocab_n)
    return net.infer_ready()

def predict(net, character, frame, configured_threads):
    from sts2env.protocol import DecisionKind, parse
    from sts2rl.features import Ragged, collate_ragged
    obs = parse(frame)
    if obs.header[0] != MODELS[character][1] or obs.num_actions < 1:
        raise ValueError("Invalid observation format or action count")
    if obs.num_actions == 1:
        return [1.0]
    # Long map sequences benefit from more CPU threads than small combat batches.
    threads = min(os.cpu_count() or 1, configured_threads or (8 if obs.decision == DecisionKind.MAP else 3))
    if torch.get_num_threads() != threads:
        torch.set_num_threads(threads)
    # Whole-run mode includes map and deck-building context, also during combat.
    batch = collate_ragged(Ragged.from_obs([obs], np.array([1], np.int32))).to("cpu")
    with torch.inference_mode():
        batch["advisor_macro"] = bool(batch["macro"].item())
        rec = None
        if net.cfg.recycle:
            # Only the token inputs are shared. Both attention and policy passes still run.
            batch["advisor_tokens"] = net._token_embeddings(batch)
            rec = net._recycle(batch)
        tokens, context, state = net._encode_checked(batch, rec)
        logits, _ = net._cand_logits(batch, tokens, context, state, None if rec is None else rec["cand"])
        probs = logits[0, :obs.num_actions].float().softmax(-1)
    if not torch.isfinite(probs).all():
        raise ValueError("Policy produced invalid scores")
    return probs.tolist()

def main():
    sys.stdin.reconfigure(encoding="utf-8")
    sys.stdout.reconfigure(encoding="utf-8")
    torch.set_num_threads(min(3, os.cpu_count() or 1))
    torch.set_num_interop_threads(1)
    print(f"CPU · PyTorch {torch.__version__} · FP32", file=sys.stderr, flush=True)
    active, net = None, None
    recent = {}
    for line in sys.stdin:
        try:
            with redirect_stdout(sys.stderr):
                req = json.loads(line)
                character = req["character"]
                family = req.get("family", "spirenet")
                operation = req.get("op", "legacy")
                if operation not in ("prepare", "infer", "legacy"):
                    raise ValueError("Unknown worker operation: " + str(operation))
                if family not in ("spirenet", "alphadefect"):
                    raise ValueError("Unknown policy family: " + str(family))
                key = (family, character, req.get("model", ""))
                configured_threads = req.get("threads", 0)
                if not isinstance(configured_threads, int) or configured_threads < 0:
                    raise ValueError("Invalid CPU thread count")
                if family == "spirenet":
                    automatic = 2 if character == "IRONCLAD" else 4
                    threads = min(os.cpu_count() or 1, configured_threads or automatic)
                    if torch.get_num_threads() != threads:
                        torch.set_num_threads(threads)
                measure = req.get("measure", False)
                load_ms = 0.
                if operation == "infer" and active != key:
                    raise ValueError("Requested model is not loaded")
                if active != key:
                    recent.clear()
                    # A failed switch must never leave a model marked ready.
                    active, net = None, None
                    start = perf_counter()
                    if family == "spirenet":
                        from policy import Policy
                        net = Policy(character, checkpoint_path=req.get("checkpoint"))
                    else:
                        net = load(character, key[2])
                    active = key
                    load_ms = (perf_counter() - start) * 1000
                if operation == "prepare":
                    result = {"ready": True, "family": family, "character": character, "model": key[2],
                              "loadMs": load_ms}
                else:
                    if measure:
                        start = perf_counter()
                    frame = base64.b64decode(req["frame"], validate=True)
                    if family == "spirenet":
                        # The policy clears per-frame rules. Only identical bytes are reusable.
                        # Bypass the cache in benchmarks so timing measures actual inference.
                        if not measure and frame in recent:
                            p, win = recent[frame]
                        else:
                            p, win = net.evaluate(frame)
                            if not measure:
                                recent[frame] = (p, win)
                                if len(recent) > 12:
                                    del recent[next(iter(recent))]
                    else:
                        p, win = predict(net, character, frame, configured_threads), None
                    result = {"p": p, "win": win, "threads": torch.get_num_threads()}
                    if measure:
                        result.update(inferMs=(perf_counter()-start)*1000, loadMs=load_ms)
        except Exception as exc:
            traceback.print_exc(file=sys.stderr)
            result = {"error": traceback.format_exc()}
        print(json.dumps(result, ensure_ascii=True, allow_nan=False), flush=True)

if __name__ == "__main__":
    main()
