"""CPU policy for SpireNet's v2.1 native public observation frames."""
import hashlib
from pathlib import Path
from types import SimpleNamespace

import numpy as np
import torch

from spire.cycle import CycleBan
from spire.model import ModelConfig, SpireNet
from spire.proto import parse_frame
from spire.schema import G, SeatCol, Table
from spire.tokenize import Tokenizer, TokenizerConfig
from spire.vocab import Vocab

BASE = Path(__file__).resolve().parent
WEIGHTS = {
    "IRONCLAD": "IRONCLAD-S49-v41954-ema.pt",
    "SILENT": "SILENT-S35v3-v133333-ema.pt",
    "DEFECT": "DEFECT-S48-v31332-ema.pt",
    "REGENT": "REGENT-S58-v8515-ema.pt",
    "NECROBINDER": "NECROBINDER-S50-v43692-ema.pt",
    "FOOL": "FOOL-S44f-v186154-ema.pt",
}


class SingleDecisionConfig(TokenizerConfig):
    """The CPU worker evaluates one position per call and needs no batch buckets."""
    def bucket(self, n_tokens):
        return n_tokens


class Policy:
    def __init__(self, character, *, optimized=True):
        if character not in WEIGHTS:
            raise ValueError(f"SpireNet v2.1 has no {character} weights")
        filename = WEIGHTS[character]
        path = BASE / "models" / filename
        manifest = (path.parent / "SHA256SUMS").read_text(encoding="ascii").splitlines()
        expected = {name: digest for digest, name in (row.split() for row in manifest)}
        with path.open("rb") as fh:
            if hashlib.file_digest(fh, "sha256").hexdigest() != expected[filename]:
                raise ValueError(f"SpireNet checkpoint checksum mismatch: {filename}")
            fh.seek(0)
            checkpoint = torch.load(fh, map_location="cpu", weights_only=True)
        info = checkpoint["extra"]
        vocab = Vocab.load(BASE / "vocab.json")
        with np.load(BASE / "catalog_features.npz", allow_pickle=False) as arrays:
            catalog = SimpleNamespace(numeric=dict(arrays), vocab=vocab, hash=int(arrays["catalog_hash"]))
            if int(arrays["vocab_hash"]) != vocab.hash:
                raise ValueError("SpireNet catalog vocabulary mismatch")
        self.hashes = (vocab.hash, catalog.hash)
        if self.hashes != (info["vocab_hash"], info["catalog_hash"]):
            raise ValueError("SpireNet catalog/checkpoint mismatch")
        self.character = vocab.id("character", character)
        settings = info["tokenizer"]
        config = (SingleDecisionConfig(**{**settings, "action_align": 1, "child_align": 1})
                  if optimized else TokenizerConfig(**settings))
        if config.public_history or config.rules_mode != "free":
            raise ValueError("Unsupported SpireNet policy input configuration")
        self.tokenizer = Tokenizer(vocab, config, native=optimized)
        self.rules = CycleBan(vocab, commit_select=config.commit_select, mode=config.rules_mode,
                              mask_dominated_potion_discard=config.mask_dominated_potion_discard,
                              mask_reward_relic_before_card=config.mask_reward_relic_before_card)
        self.net = SpireNet(self.tokenizer.layout, ModelConfig(**info["model_config"]), catalog)
        self.net.load_state_dict(checkpoint["ema"], strict=True)
        self.net.eval().requires_grad_(False)
        if optimized:
            with torch.inference_mode():
                table = torch.cat([self.net.ids.weight, self.net.static(self.net.ids.weight)])
                self.net.register_buffer("_advisor_embeddings", table, persistent=False)

    @torch.inference_mode()
    def predict(self, payload):
        frame = parse_frame(payload)
        if not frame.is_obs or frame.n_actions < 1 or (frame.vocab_hash, frame.catalog_hash) != self.hashes:
            raise ValueError("Unexpected SpireNet observation or vocabulary")
        seat = frame.gvals[G.ACTING_SEAT]
        seats = frame.table(Table.SEATS)
        if not 0 <= seat < len(seats) or seats[seat, SeatCol.CHARACTER_ID] != self.character:
            raise ValueError("SpireNet observation and requested character differ")
        if frame.n_actions == 1:
            return [1.0]
        encoded = self.tokenizer.encode_batch((frame,))
        # The player chooses the action. Only rules derivable from the current
        # screen may be applied, never assume that a recommendation was followed.
        self.rules.clear()
        self.rules.observe(frame, encoded.sample(0))
        batch = self.tokenizer.collate_encoded(encoded)
        scores = self.net(batch)["logits"][0, :frame.n_actions]
        probs = scores.float().softmax(-1)
        if not probs.isfinite().all():
            raise ValueError("SpireNet returned invalid action probabilities")
        return probs.tolist()
