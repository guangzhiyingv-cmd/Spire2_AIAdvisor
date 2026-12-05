"""Independently recount selected and offered card IDs from the recorded action rows."""
import argparse
import csv
import gzip
import hashlib
import json
from collections import Counter
from pathlib import Path

from tickets import GAME, LIMIT, ROLES, seed


def require(value, message):
    if not value:
        raise ValueError(message)


def verify(results, output):
    data = json.loads(gzip.decompress((output / "card-picks-v1.json.gz").read_bytes()))
    panel = (output / "panel.json").read_bytes()
    require(hashlib.sha256(panel).hexdigest() == data["selection_sha256"], "panel hash")
    records = {(r, i): (s, h) for r, i, s, h in json.loads(panel)}
    require(len(records) == len(ROLES) * LIMIT == len(json.loads(panel)), "panel size")
    require([c["id"] for c in data["characters"]] == list(ROLES), "role list")
    require(data["game_sha256"] == GAME and data["ascension"] == 10, "game")
    models = {name.split("-")[0]: sha for sha, name in
              (line.split() for line in (Path(__file__).resolve().parents[2] /
               "spirenet/models/SHA256SUMS").read_text().splitlines())}
    expected_csv = {}
    for c in data["characters"]:
        r = c["id"]
        paths = results / r
        require(c["source"] == "SpireNet" and c["model_version"] == "v2.2" and
                models[r] == c["model_sha256"], r)
        require(c["games"] == len(list(paths.glob("*.started"))) ==
                len(list(paths.glob("*.json.gz"))) == LIMIT, r)
        require(not list(paths.glob("*.writing")), "unfinished output")
        pool = set(c["normal_pool_ids"])
        require(len(pool) == 80, r)
        groups, offers, picks = Counter(), Counter(), Counter()
        wins = 0
        reasons = Counter()
        for i in range(LIMIT):
            name, sha = records[r, i]
            raw = (paths / f"{i:04}.json.gz").read_bytes()
            g = json.loads(gzip.decompress(raw))
            require(name == seed(r, i)[0] == g["seed"] == (paths / f"{i:04}.started").read_text()
                    and hashlib.sha256(raw).hexdigest() == sha, (r, i))
            require(g["sha256"] == models[r] and g["role"] == r and g["index"] == i
                    and g["game"] == GAME and g["ascension"] == 10, (r, i))
            require((g["result"], g["reason"]) in {("WIN", "WIN"), ("LOSS", "DEATH"), ("LOSS", "COMBAT_TURN_CAP")}, (r, i))
            reasons[g["reason"]] += 1
            wins += g["result"] == "WIN"
            for o in g["offers"]:
                if o["reason"] or o["reroll"] or not o["resolved"]:
                    continue
                pos = o["act"], o["floor"]
                groups[pos] += 1
                seen, taken = set(), set()
                for step, version, action, slot, card, upgrade, chosen in o["views"]:
                    if card in pool:
                        seen.add(card)
                        if chosen:
                            taken.add(card)
                offers.update((pos, card) for card in seen)
                picks.update((pos, card) for card in taken)
        require(reasons == c["terminal_reasons"], r)
        require(wins == c["wins"] and groups.total() == c["rewards"], r)
        require(len(groups) == len(c["floors"]), r)
        for row in c["floors"]:
            pos = row["act"], row["floor"]
            require(groups.pop(pos) == row["rewards"], pos)
            for item in row["cards"]:
                key = pos, item["id"]
                require((offers.pop(key), picks.pop(key, 0)) ==
                        (item["offered"], item["picked"]), key)
        require(not (groups or offers or picks), r)
        for scope, match in [("全局", lambda f: True),
                             *((f"第{a}幕", lambda f, a=a: f["act"] == a) for a in range(1, 4)),
                             *((f"第{n}层", lambda f, n=n: f["floor"] == n)
                               for n in {f["floor"] for f in c["floors"]})]:
            counts = {card: [0, 0] for card in pool}
            for f in filter(match, c["floors"]):
                for item in f["cards"]:
                    pair = counts[item["id"]]
                    pair[0] += item["offered"]
                    pair[1] += item["picked"]
            for card, (a, k) in counts.items():
                expected_csv[r, scope, card] = [str(a), str(k), f"{k/a:.2%}" if a else ""]
        print(r, LIMIT, wins, c["rewards"])
    with (output / "card-picks-v2.2.csv").open(encoding="utf-8-sig", newline="") as stream:
        rows = csv.reader(stream)
        next(rows)
        for r, scope, card, *values in rows:
            require(expected_csv.pop((r, scope, card)) == values, (r, scope, card))
    require(not expected_csv, "missing CSV rows")
    print("All records, reward counts and CSV rows verified.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("results", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    verify(args.results, args.output)
