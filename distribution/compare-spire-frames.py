"""Replay SpireAdvisor's logged observations with an installed Advisor CPU policy.

Pass an installed mod directory, a SpireAdvisor frames/<game> folder and its
decisions-*.jsonl file(s). Automatic steps share the next decision's step ID.
Compare rankings by action row on the very same bytes, before either mod clicks.
"""
import argparse
import json
from pathlib import Path
import struct
import sys


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mod", type=Path)
    parser.add_argument("frames", type=Path)
    parser.add_argument("logs", type=Path, nargs="+")
    parser.add_argument("--role", default="IRONCLAD")
    args = parser.parse_args()
    sys.path.insert(0, str(args.mod.resolve() / "spirenet"))
    import torch
    from policy import Policy

    torch.set_num_threads(2)
    policy = Policy(args.role.upper())
    frames = {}
    for path in sorted(args.frames.glob("*.bin")):
        if path.name.endswith("-auto.bin"):
            continue
        with path.open("rb") as f:
            step, = struct.unpack_from("<i", f.read(28), 24)
        if step in frames:
            raise ValueError(f"Ambiguous frame for step {step}")
        frames[step] = path
    seen = set()
    differences = 0
    max_delta = 0
    for log in args.logs:
        for line in log.read_text(encoding="utf-8-sig").splitlines():
            row = json.loads(line)
            if row["game"] != args.frames.name or not row["top3"]:
                continue
            step = row["step"]
            path = frames[step]
            if path.stem.split("-", 1)[1] != row["kind"] or step in seen:
                raise ValueError(f"Unexpected decision at step {step}")
            seen.add(step)
            scores, win = policy.evaluate(path.read_bytes())
            best = max(range(len(scores)), key=scores.__getitem__)
            top = row["top3"][0]
            different = scores[best] > scores[top["row"]]
            differences += int(different)
            delta = max(abs(scores[a["row"]] - a["prob"]) for a in row["top3"])
            max_delta = max(max_delta, delta)
            if different or row.get("ux_guard_event"):
                print(json.dumps(dict(step=step, frame=path.name, spire=top, advisor_row=best,
                                      advisor_prob=scores[best], scores=scores, different=different,
                                      guard=row.get("ux_guard_event"), win=win), ensure_ascii=False))
    if not seen:
        raise ValueError("No matching decisions")
    print(f"Compared {len(seen)} decisions, {differences} different first choices, "
          f"max reported top-three probability delta {max_delta:.8g}, "
          f"{len(frames) - len(seen)} frames without a scored log entry")


if __name__ == "__main__":
    main()
