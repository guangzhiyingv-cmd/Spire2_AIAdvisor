"""Replay the actual A10 floor 25 choice, changing only its two source fields."""
from pathlib import Path
import sys

root = Path(__file__).resolve().parent
mod = Path(sys.argv[1]).resolve()
sys.path.insert(0, str(mod / "spirenet"))
import torch
from policy import Policy
from spire.proto import parse_frame
from spire.schema import G
from spire.vocab import Vocab

torch.set_num_threads(2)
policy = Policy("IRONCLAD")
payload = (root / "fixtures/UMMQ1BUSYHBZ-floor25.frame").read_bytes()
frame = parse_frame(payload)
assert frame.n_actions == 10
assert frame.gvals[G.PROMPT_SOURCE_CAT] == frame.gvals[G.PROMPT_SOURCE_ID] == 0
headbutt = Vocab.load(mod / "spirenet/vocab.json").id("card", "HEADBUTT")
assert headbutt == 303
words = frame.words.copy()
words[16 + G.PROMPT_SOURCE_CAT] = 1
words[16 + G.PROMPT_SOURCE_ID] = headbutt
for label, data, best, expected in (
    ("missing", payload, 2, (0.410899, 0.320676)),
    ("Headbutt", words.tobytes(), 5, (0.262023, 0.472010)),
):
    scores, _ = policy.evaluate(data)
    assert scores.index(max(scores)) == best
    assert max(abs(scores[i] - p) for i, p in zip((2, 5), expected)) < 0.001
    print(f"{label}: Conflagration {scores[2]:.4%}, Pommel Strike+ {scores[5]:.4%}")
