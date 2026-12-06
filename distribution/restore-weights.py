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
            plain = "AlphaDefectAdvisor/spirenet/models/" + name
            packed = "安装资源/" + plain + ".planes"
            if packed in bundle.namelist():
                with bundle.open(packed) as src, staged.open("xb") as dst:
                    while block := src.read(1 << 20):
                        raw = bytearray(len(block))
                        start = 0
                        for lane in range(4):
                            end = start + len(range(lane, len(block), 4))
                            raw[lane::4] = block[start:end]
                            start = end
                        dst.write(raw)
            elif plain in bundle.namelist():
                with bundle.open(plain) as src, staged.open("xb") as dst:
                    shutil.copyfileobj(src, dst)
            else:
                raise ValueError(f"Missing {name}. Use the Beta installer ZIP for all six roles.")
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
    parser.add_argument("archive", type=Path, help="Six-character Beta installer ZIP with matching weights (Windows or Mac)")
    restore(parser.parse_args().archive, Path(__file__).resolve().parents[1] / "spirenet/models")
