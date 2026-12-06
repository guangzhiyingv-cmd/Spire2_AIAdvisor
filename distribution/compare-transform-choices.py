"""Replay paired transform captures using the two original Python inference implementations.

Run with the installed AlphaDefectAdvisor and SpireAdvisor 1.7.4 directories.
Both use the same v2.2 checkpoints. The stable game lacks APIs needed by
SpireAdvisor, so its captures only test the two inference engines on one input.
"""
import argparse
import csv
import json
from pathlib import Path
import subprocess
import sys
from zipfile import ZipFile


def cases(z):
    for name in sorted(z.namelist()):
        if name.endswith("/ours.frame"):
            yield name.rsplit("/", 1)[0]


def score(args):
    # Both projects import a package named spire. Keep their module caches separate.
    ours = args.engine == "ours"
    sys.path.insert(0, str(args.mod / "spirenet" if ours else args.spire / "server"))
    import torch
    torch.set_num_threads(2)
    from spire.proto import parse_frame
    from spire.schema import ActionCol, CardCol, Table, Zone
    from spire.vocab import Vocab

    if ours:
        from policy import Policy
    else:
        from infer import AdvisorEngine, load_model

    vocab = Vocab.load(args.mod / "spirenet/vocab.json")
    models, results = {}, {}
    with ZipFile(args.frames) as z:
        for key in cases(z):
            branch, role, event, step = key.split("/")
            if role not in models:
                if ours:
                    models[role] = Policy(role)
                else:
                    from hashlib import sha256
                    root = args.mod / "spirenet/models"
                    matches = [line.split() for line in (root / "SHA256SUMS").read_text().splitlines()
                               if line.strip() and line.split()[-1].startswith(role + "-")]
                    [(digest, filename)] = matches
                    path = root / filename
                    if sha256(path.read_bytes()).hexdigest() != digest:
                        raise ValueError(f"Wrong checkpoint for {role}")
                    model = load_model(path, device=torch.device("cpu"), vocab_dir=args.spire / "vocab")
                    models[role] = AdvisorEngine.from_loaded_model(model)
            data = z.read(key + ("/ours.frame" if ours or branch == "stable" else "/spire.frame"))
            frame = parse_frame(data)
            cards = frame.table(Table.CARDS)
            previews = cards[cards[:, CardCol.ZONE] == Zone.PREVIEW]
            if bool(len(previews)) != (event in ("claws", "claws-f7")):
                raise ValueError(f"Unexpected transform preview in {key}")
            labels = []
            for row in frame.table(Table.ACTIONS)[:, ActionCol.SRC_ROW]:
                if row < 0:
                    labels.append("confirm" if int(step) else "skip")
                else:
                    card = cards[row]
                    labels.append(vocab["card"].entries[card[CardCol.CARD_ID]] + "+" * card[CardCol.UPGRADE_LEVEL])
            if ours:
                probs, win = models[role].evaluate(data)
            else:
                result = models[role].infer(req_id=1, game=key, frame_bytes=data)
                if not result["ok"] or result["ux_guard_event"]:
                    raise ValueError(result)
                probs = [a["prob"] for a in sorted(result["actions"], key=lambda a: a["row"])]
                win = result["pwin"]
            results[key] = [labels, probs, win]
    print(json.dumps(results, allow_nan=False))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mod", type=Path)
    parser.add_argument("spire", type=Path)
    parser.add_argument("--frames", type=Path, default=Path(__file__).parent / "fixtures/transform-parity.zip")
    parser.add_argument("--engine", choices=["ours", "spire"], help=argparse.SUPPRESS)
    args = parser.parse_args()
    if args.engine:
        return score(args)
    clicked = {}
    with ZipFile(args.frames) as z:
        keys = list(cases(z))
        if not keys:
            raise ValueError("No captures")
        for key in keys:
            if "-f7/" in key:
                clicked[key] = int(z.read(key + "/row.txt"))
            if key.startswith("stable/"):
                continue
            a, b = (z.read(key + "/" + side + ".frame") for side in ("ours", "spire"))
            # Header word 14 is encoder elapsed time (HostUs). Compare everything else.
            if a[:56] != b[:56] or a[60:] != b[60:]:
                raise ValueError(f"Different encoded observations in {key}")
    def replay(side):
        cmd = [sys.executable, "-B", __file__, str(args.mod.resolve()), str(args.spire.resolve()),
               "--frames", str(args.frames.resolve()), "--engine", side]
        return json.loads(subprocess.check_output(cmd).splitlines()[-1])
    ours, theirs = replay("ours"), replay("spire")
    out = csv.writer(sys.stdout, lineterminator="\n")
    out.writerow(["capture", "comparison", "actions", "top", "ours", "spire", "max_action_delta", "win_delta", "f7_row"])
    for key in keys:
        labels, a, va = ours[key]
        other, b, vb = theirs[key]
        i = max(range(len(a)), key=a.__getitem__)
        delta = max(abs(x-y) for x, y in zip(a, b, strict=True))
        if labels != other or len(a) != len(labels) or b[i] != max(b) or max(delta, abs(va-vb)) > 1e-5:
            raise ValueError(f"Different choices or scores in {key}: {ours[key]} / {theirs[key]}")
        if key in clicked and clicked[key] != i:
            raise ValueError(f"F7 selected row {clicked[key]} instead of {i} in {key}")
        scope = "shared input" if key.startswith("stable/") else "paired captures"
        out.writerow([key, scope, len(a), labels[i], a[i], b[i], delta, abs(va-vb), clicked.get(key, "")])


if __name__ == "__main__":
    main()
