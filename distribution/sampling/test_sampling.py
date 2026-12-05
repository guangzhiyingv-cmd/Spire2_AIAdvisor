"""No host or GPU required. These fixtures never issue a game reset."""
from concurrent.futures import ThreadPoolExecutor
import contextlib
import gzip
import io
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from aggregate import summarize
from tickets import GAME, LIMIT, ROLES, reserve, seed


class Quota(unittest.TestCase):
    def test_range_and_unique_seeds(self):
        self.assertEqual(LIMIT, 1000)
        self.assertEqual(len({seed(r, i) for r in ROLES for i in range(LIMIT)}), 6000)
        for i in (-1, 1000, 1001, True):
            with self.assertRaises(ValueError):
                seed("IRONCLAD", i)

    def test_parallel_claim_and_restart(self):
        with TemporaryDirectory() as root:
            with ThreadPoolExecutor(max_workers=8) as pool:
                claimed = list(pool.map(lambda _: reserve(root, "IRONCLAD", 999), range(24)))
            self.assertEqual([x for x in claimed if x], [seed("IRONCLAD", 999)])
            self.assertIsNone(reserve(root, "IRONCLAD", 999))
            self.assertIsNotNone(reserve(root, "SILENT", 999))


class Rewards(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name) / "IRONCLAD"
        name, _ = reserve(temp.name, "IRONCLAD", 0)
        self.offer = dict(number=1, act=1, floor=2, room="Elite", resolved=True, reason="",
                          reroll=False, current=["A", "B"], picked=["A"],
                          views=[[1,1,0,0,"A",0,0], [1,1,1,1,"B",0,0], [2,2,0,0,"A",1,1]])
        self.game = dict(role="IRONCLAD", game=GAME, sha256="test", ascension=10, flags=134216475,
                         result="WIN", reason="WIN", steps=10, act=3, floor=50, index=0,
                         seed=name, audit={}, unopened=0, offers=[self.offer])

    def read(self, partial=True):
        (self.folder/"0000.json.gz").write_bytes(gzip.compress(json.dumps(self.game).encode()))
        with contextlib.redirect_stdout(io.StringIO()):
            return summarize(self.folder, "IRONCLAD", {"A":1,"B":2}, ["A","B"], "test", [], partial)

    def test_duplicate_upgrades_skip_and_unresolved(self):
        self.game["offers"] += [
            dict(self.offer, number=2, act=2, floor=21, picked=[], views=self.offer["views"][:2]),
            dict(self.offer, number=3, resolved=False)]
        data, audit = self.read()
        self.assertEqual(data["rewards"], 2)
        self.assertEqual(data["floors"][0]["cards"][0], dict(id="A", offered=1, picked=1))
        self.assertEqual(data["floors"][1]["cards"][0], dict(id="A", offered=1, picked=0))
        self.assertEqual(audit["audit"]["skipped"], 1)
        self.assertEqual(audit["audit"]["unresolved"], 1)

    def test_incomplete_or_extra_ticket(self):
        with self.assertRaises(ValueError):
            self.read(False)
        (self.folder/"1000.started").write_text("excess")
        with self.assertRaises(ValueError):
            self.read()

    def test_corrupt_input(self):
        for key, value in (("sha256","other"), ("seed","other"), ("role","FOOL"), ("index",1000)):
            with self.subTest(key=key):
                original = self.game[key]
                self.game[key] = value
                with self.assertRaises(ValueError):
                    self.read()
                self.game[key] = original
        self.offer["picked"] = ["B"]
        with self.assertRaises(ValueError):
            self.read()


if __name__ == "__main__":
    unittest.main()
