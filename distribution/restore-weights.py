"""Restore the six release weights to a source checkout without overwriting local edits."""
import argparse
import hashlib
import shutil
import tempfile
import zipfile
from pathlib import Path


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def restore(archive, dest):
    rows = [line.split() for line in (dest / "SHA256SUMS").read_text("ascii").splitlines()]
    if len(rows) != 6 or len({name for _, name in rows}) != 6:
        raise ValueError("Expected six distinct checkpoints")
    with zipfile.ZipFile(archive) as bundle, tempfile.TemporaryDirectory(dir=dest) as tmp:
        pending = []
        for expected, name in rows:
            if Path(name).name != name or not name.endswith(".pt") or "\\" in name:
                raise ValueError(name)
            target = dest / name
            if target.exists():
                if digest(target) != expected:
                    raise ValueError(f"Local checkpoint differs, left untouched: {target}")
                continue
            staged = Path(tmp) / name
            with bundle.open("AlphaDefectAdvisor/spirenet/models/" + name) as src, staged.open("xb") as dst:
                shutil.copyfileobj(src, dst)
            if digest(staged) != expected:
                raise ValueError(f"Checksum mismatch: {name}")
            pending.append((staged, target))
        for staged, target in pending:
            if target.exists():
                raise FileExistsError(target)
            staged.rename(target)
    print(f"Verified six checkpoints, restored {len(pending)}.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path, help="3.0.0 Update or manual install ZIP")
    restore(parser.parse_args().archive, Path(__file__).resolve().parents[1] / "spirenet/models")
