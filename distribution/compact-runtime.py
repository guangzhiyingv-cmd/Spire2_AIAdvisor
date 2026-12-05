"""Build the Windows inference runtime from a verified legacy runtime ZIP.

Requires Python 3.11+ and PowerShell 7. The game uses its bundled .NET Brotli
and tar readers. No new dependency is installed on the player's machine.
"""
import argparse
import hashlib
from pathlib import Path, PurePosixPath
import struct
import subprocess
import tarfile
import tempfile
import zipfile


def keep(name):
    # Keep license notices, all runtime DLLs and Python modules imported by
    # torch (including torch.testing). Never prune from a live installation.
    path = PurePosixPath(name)
    if any(word in path.name.lower() for word in ("license", "copying", "notice")):
        return True
    if not name.startswith("python/Lib/site-packages/"):
        return True
    rel = name.removeprefix("python/Lib/site-packages/")
    if rel.startswith(("torch/include/", "torch/share/cmake/", "torch/bin/protoc.exe",
                       "numpy/_core/include/", "pip/", "pip-")):
        return False
    if path.suffix.lower() in {".lib", ".a", ".pdb"}:
        return False
    return not ("tests" in path.parts and rel.startswith(("numpy/", "sympy/", "networkx/", "mpmath/")))


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def build(source, dest):
    if sha(source) != source.with_suffix(".sha256").read_text().strip().lower():
        raise ValueError("Source runtime hash mismatch")
    dest.mkdir(parents=True, exist_ok=True)
    target = dest / "runtime.pack"
    if source.resolve() == target.resolve():
        raise ValueError("Build into a separate directory")
    with tempfile.TemporaryDirectory(dir=dest) as tmp:
        tar = Path(tmp) / "payload.tar"
        count = size = 0
        with zipfile.ZipFile(source) as old, tarfile.open(tar, "w", format=tarfile.USTAR_FORMAT) as out:
            for item in sorted(old.infolist(), key=lambda f: f.filename):
                if item.is_dir() or not keep(item.filename):
                    continue
                entry = tarfile.TarInfo(item.filename)
                entry.size = item.file_size
                with old.open(item) as data:
                    out.addfile(entry, data)
                count += 1
                size += item.file_size
        print(f"Kept {count} files, {size:,} bytes", flush=True)
        pack = Path(tmp) / "runtime.pack"
        pack.write_bytes(struct.pack("<8sqI", b"SCTARBR1", size, count))
        subprocess.run(["pwsh", "-NoProfile", "-File", str(Path(__file__).with_name("brotli-runtime.ps1")),
                        str(tar), str(pack)], check=True)
        digest = sha(pack)
        pack.replace(target)
        target.with_suffix(".sha256").write_text(digest, encoding="ascii")
        print(target.stat().st_size, digest)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("dest", type=Path)
    args = parser.parse_args()
    build(args.source, args.dest)
