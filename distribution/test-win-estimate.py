"""Check both HUD numbers against one actual SpireNet forward per bundled frame."""
import sys
from pathlib import Path

import torch

ROOT = Path(__file__).resolve().parents[1] / "spirenet"
sys.path.insert(0, str(ROOT))
from policy import Policy, WEIGHTS

torch.set_num_threads(3)
for role in WEIGHTS:
    model = Policy(role)
    reference = Policy(role, optimized=False)
    frames = sorted((ROOT / "probes" / ("" if role == "IRONCLAD" else role)).glob("*.frame"))
    assert frames, role
    outputs = []
    hook = model.net.register_forward_hook(lambda module, args, out: outputs.append(out))
    for frame in frames:
        outputs.clear()
        scores, win = model.evaluate(frame.read_bytes())
        assert len(outputs) == 1
        expected = outputs[0]["pwin_logit"][0].float().sigmoid().item()
        assert win == expected and 0 <= win <= 1
        assert scores == outputs[0]["logits"][0, :len(scores)].float().softmax(-1).tolist()
        baseline, old_win = reference.evaluate(frame.read_bytes())
        assert len(scores) == len(baseline) and max(abs(a-b) for a,b in zip(scores, baseline)) < 5e-5
        assert abs(win-old_win) < 5e-5 and scores.index(max(scores)) == baseline.index(max(baseline))
        print(role, frame.stem, f"win={win:.4f} best={max(scores):.4f}")
    hook.remove()
