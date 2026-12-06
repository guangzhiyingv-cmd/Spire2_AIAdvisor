"""Replay Claws observations. Pass an installed mod directory and optionally a fresh capture directory."""
from pathlib import Path
import sys

mod = Path(sys.argv[1]).resolve()
fixtures = Path(sys.argv[2]) if len(sys.argv) > 2 else Path(__file__).parent / "fixtures" / "claws"
sys.path.insert(0, str(mod / "spirenet"))

import numpy as np
import torch
from policy import Policy
from spire.proto import parse_frame
from spire.schema import ActionCol, CardCol as C, Table, Zone
from spire.vocab import Vocab

torch.set_num_threads(2)
policy = Policy("IRONCLAD")
vocab = Vocab.load(mod / "spirenet/vocab.json")
data = {name: (fixtures / f"{name}.frame").read_bytes() for name in ("known", "blind", "unknown")}
frames = {name: parse_frame(payload) for name, payload in data.items()}
cards = frames["known"].table(Table.CARDS)
choices = set(np.flatnonzero(cards[:, C.ZONE] == Zone.CHOICE))
previews = cards[cards[:, C.ZONE] == Zone.PREVIEW]
assert choices and sorted(previews[:, C.LINK_ROW]) == sorted(choices)
assert all(previews[:, C.CARD_ID] == vocab.id("card", "MAUL"))

# This fixture has plain cards and one upgraded Strike with a compatible Sharp enchantment.
fields = [C.UPGRADE_LEVEL, C.ENCHANT_ID, C.ENCHANT_AMOUNT]
assert any(row[C.UPGRADE_LEVEL] == 1 and row[C.ENCHANT_AMOUNT] == 2 for row in previews)
assert any(row[C.UPGRADE_LEVEL] == 0 and row[C.ENCHANT_ID] == 0 for row in previews)
for row in previews:
    assert np.array_equal(row[fields], cards[row[C.LINK_ROW], fields])

for name in ("blind", "unknown"):
    assert Zone.PREVIEW not in frames[name].table(Table.CARDS)[:, C.ZONE]
actions = frames["known"].table(Table.ACTIONS)
assert np.array_equal(actions, frames["blind"].table(Table.ACTIONS))
assert np.array_equal(cards[cards[:, C.ZONE] != Zone.PREVIEW], frames["blind"].table(Table.CARDS))

scores = {}
for name, payload in data.items():
    probs, value = policy.evaluate(payload)
    assert len(probs) == frames[name].n_actions and np.isfinite(value)
    assert np.isfinite(probs).all() and abs(sum(probs) - 1) < 1e-5
    scores[name] = probs
assert not np.allclose(scores["known"], scores["blind"])
for i, action in enumerate(actions):
    source = action[ActionCol.SRC_ROW]
    if source in choices:
        card = cards[source]
        title = vocab["card"].entries[card[C.CARD_ID]] + "+" * card[C.UPGRADE_LEVEL]
        print(f"{title:24} blind {scores['blind'][i]:7.2%}   preview {scores['known'][i]:7.2%}")
