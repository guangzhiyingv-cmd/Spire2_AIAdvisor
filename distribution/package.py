"""Build one installable mod ZIP using the matching 2.1.1 CPU runtime."""
import argparse
import gzip
import hashlib
import json
from pathlib import Path
import zipfile


ROOT = Path(__file__).resolve().parents[1]
MOD = "AlphaDefectAdvisor/"


def package(runtime_from, dll, pck, output):
    statistics = ROOT / "cardstats" / "card-picks-v1.json.gz"
    with gzip.open(statistics, "rt", encoding="utf-8") as stream:
        data = json.load(stream)
    if data.get("schema") != 1 or data.get("ascension") != 10 or not any(
        character["games"] and character["rewards"] for character in data["characters"]
    ):
        raise ValueError("Expected verified A10 card reward statistics in the distribution")
    temporary = output.with_suffix(".partial")
    output.parent.mkdir(parents=True, exist_ok=True)
    try:
        with zipfile.ZipFile(runtime_from) as base, zipfile.ZipFile(
            temporary, "w", zipfile.ZIP_DEFLATED, compresslevel=3
        ) as archive:
            packs = [name for name in base.namelist() if name in
                     (MOD + "runtime.pack", MOD + "runtime-osx-arm64.pack")]
            if len(packs) != 1:
                raise ValueError("Expected exactly one platform runtime in the base ZIP")
            pack = packs[0]
            digest_file = pack.removesuffix(".pack") + ".sha256"
            expected = base.read(digest_file).decode("ascii").strip().lower()
            digest = hashlib.sha256()
            info = zipfile.ZipInfo(pack)
            info.compress_type = zipfile.ZIP_STORED  # The runtime is already compressed.
            with base.open(pack) as source, archive.open(info, "w") as target:
                while chunk := source.read(1024 * 1024):
                    digest.update(chunk)
                    target.write(chunk)
            if digest.hexdigest() != expected:
                raise ValueError("Runtime SHA-256 mismatch")
            archive.writestr(digest_file, expected)
            for name in base.namelist():
                if name.startswith(MOD + "licenses/CPython-macOS/") and not name.endswith("/"):
                    archive.writestr(name, base.read(name))
            archive.write(dll, MOD + "AlphaDefectAdvisor.dll")
            archive.write(pck, MOD + "AlphaDefectAdvisor.pck")
            archive.write(statistics, MOD + "cardstats/" + statistics.name, compress_type=zipfile.ZIP_STORED)
            for name in ("AlphaDefectAdvisor.json", "worker.py", "vocab.txt"):
                archive.write(ROOT / name, MOD + name)
            for name in ("LICENSE-AlphaDefect.txt", "NOTICE-AlphaDefect.md"):
                archive.write(ROOT / name, MOD + "licenses/" + name)
            weights = {line.split()[1] for line in (ROOT / "spirenet/models/SHA256SUMS").read_text().splitlines()}
            for name in weights:
                if not (ROOT / "spirenet/models" / name).is_file():
                    raise FileNotFoundError(name)
            for directory in ("assets", "licenses", "probes", "spirenet"):
                for path in sorted((ROOT / directory).rglob("*")):
                    if not path.is_file() or "__pycache__" in path.parts or path.suffix == ".pyc":
                        continue
                    if path.suffix == ".pyd" or path.name == "catalog_features.npz":
                        continue
                    if path.suffix == ".pt" and path.name not in weights:
                        continue
                    archive.write(path, MOD + path.relative_to(ROOT).as_posix())
        temporary.replace(output)
    finally:
        temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime-from", type=Path, required=True, help="2.1.1 mod ZIP for this platform")
    parser.add_argument("--dll", type=Path, default=ROOT / "bin/Release/net9.0/AlphaDefectAdvisor.dll")
    parser.add_argument("--pck", type=Path, default=ROOT / "release/AlphaDefectAdvisor.pck")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    package(args.runtime_from, args.dll, args.pck, args.output)
