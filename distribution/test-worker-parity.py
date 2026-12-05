"""Compare two shipped workers on identical public frames, including every action."""
import argparse
import base64
import json
import math
from pathlib import Path
import subprocess

ROLES = ("IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL")


def evaluate(python, mod, requests):
    lines = "".join(json.dumps(req) + "\n" for req in requests)
    process = subprocess.run([python, "-B", mod / "worker.py"], input=lines, text=True,
                             encoding="utf8", errors="replace", capture_output=True, timeout=240)
    results = [json.loads(line) for line in process.stdout.splitlines()]
    if process.returncode or len(results) != len(requests) or any("error" in r for r in results):
        raise RuntimeError(process.stderr[-3000:])
    return results


def compare(old_python, old_mod, python, mod):
    requests = []
    for role in ROLES:
        folder = old_mod / "spirenet/probes" / ("" if role == "IRONCLAD" else role)
        for scene in ("COMBAT", "MAP", "SHOP", "CARD_REWARD"):
            data = (folder / (scene + ".frame")).read_bytes()
            requests.append(dict(character=role, threads=2, frame=base64.b64encode(data).decode("ascii")))
    before = evaluate(old_python, old_mod, requests)
    after = evaluate(python, mod, requests)
    for i, (a, b) in enumerate(zip(before, after, strict=True)):
        if (not b["p"] or not math.isclose(sum(b["p"]), 1, abs_tol=1e-5)
                or not 0 <= b["win"] <= 1 or a["p"] != b["p"] or a["win"] != b["win"]):
            raise ValueError(f"Mismatch on frame {i} ({requests[i]['character']})")
    print(f"PASS {len(after)} frames, {sum(len(r['p']) for r in after)} action probabilities and all win estimates identical")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("old_python", "old_mod", "python", "mod"):
        parser.add_argument(arg, type=Path)
    compare(**vars(parser.parse_args()))
