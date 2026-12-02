"""Export the v2.1 model's numeric features from a matching local SpireHost catalog."""
import argparse
import os
import sys
from pathlib import Path

import numpy as np
import torch

ROOT = Path(__file__).resolve().parents[1] / "spirenet"
sys.path.insert(0, str(ROOT))
from spire.fool_mech import build_fool_card_table
from spire.class_deck_mech import build_class_deck_card_table, build_class_deck_power_table, build_relic_trader_static_table
from spire.class_mech import build_class_mech_tables
from spire.model import _static_matrix
from spire.relic_mech import build_relic_mech_tables
from spire.tactical_mech import build_tactical_mech_tables, load_localization_tables
from spire.tokenize import Tokenizer, TokenizerConfig
from spire.vocab import Vocab, Catalog


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("catalog", type=Path)
    parser.add_argument("localization", type=Path)
    args = parser.parse_args()
    vocab = Vocab.load(ROOT / "vocab.json")
    catalog = Catalog.load(args.catalog, vocab)
    desc = torch.load(ROOT / "models" / "SILENT-S35v3-v133333-ema.pt", weights_only=True, map_location="cpu")["extra"]
    if (catalog.hash, vocab.hash) != (desc["catalog_hash"], desc["vocab_hash"]):
        raise ValueError("Catalog or vocabulary mismatch")
    if not args.localization.is_file():
        raise FileNotFoundError(args.localization)
    texts = load_localization_tables(args.localization)
    if not all(texts.get(k) for k in ("powers", "events", "ancients")):
        raise ValueError("Missing English localization tables")
    layout = Tokenizer(vocab, TokenizerConfig(**desc["tokenizer"])).layout
    out = {"vocab_hash": vocab.hash, "catalog_hash": catalog.hash}
    for cat, (_, rows, levels) in layout.static.items():
        out["x_" + cat], out["valid_" + cat] = _static_matrix(catalog, cat, rows, levels)
    size = lambda cat: layout.regions[cat][1]
    out["card"], out["potion"], out["var"] = build_class_mech_tables(
        catalog, size("card"), size("potion"), size("var_name"))
    out["relic"], out["threshold"] = build_relic_mech_tables(catalog, size("relic"))
    out["power"], out["event"] = build_tactical_mech_tables(
        catalog, size("power"), size("event_option_key"), texts)
    os.environ["SPIREHOST_LOCALIZATION"] = str(args.localization.resolve())
    out["fool_card"] = build_fool_card_table(catalog, size("card"))
    out["deck_card"], out["deck_attack"], out["deck_cost"] = build_class_deck_card_table(catalog, size("card"))
    out["deck_power"] = build_class_deck_power_table(vocab, catalog, size("power"))
    out["deck_trader"] = build_relic_trader_static_table(vocab, catalog, size("relic"))
    np.savez_compressed(ROOT / "catalog_features.npz", **out)


if __name__ == "__main__":
    main()
