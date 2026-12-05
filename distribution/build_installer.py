"""Build four self-contained installers from a verified dual-branch Workshop payload."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
from pathlib import Path
import json
import os
import subprocess
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "distribution/installer"
RESOURCE = "安装资源/"
ADVISOR = "AlphaDefectAdvisor"
BASELIB = "BaseLib"
PLATFORMS = (("windows", "amd64", "Windows-x64"), ("darwin", "arm64", "macOS-Apple-Silicon"))
BRANCHES = (("Stable", "0.111.1"), ("Beta", "0.114.0"))


def entry(name, executable=False):
    info = zipfile.ZipInfo(name)
    info.create_system = 3
    info.external_attr = (0o100755 if executable else 0o100644) << 16
    info.compress_type = zipfile.ZIP_STORED if name.endswith((".pack", ".gz")) else zipfile.ZIP_DEFLATED
    return info


def encode_weights(data):
    for offset in range(0, len(data), 1 << 20):
        block = data[offset:offset + (1 << 20)]
        for lane in range(4):
            yield block[lane::4]


def include(name, windows, game):
    if name.startswith(ADVISOR + "-") and name.endswith(".bin"):
        return name == f"{ADVISOR}-{game}.bin"
    if name.startswith("runtime"):
        return name.startswith("runtime." if windows else "runtime-osx-arm64.")
    if windows and name.startswith("licenses/CPython-macOS/"):
        return False
    return game != "0.111.1" or not name.startswith(("spirenet/models/FOOL-", "spirenet/probes/FOOL/"))


def build(args, platform, label, binary, branch, game, payload):
    windows = platform == "windows"
    manifest = json.loads((ROOT / (ADVISOR + ".json")).read_bytes())
    manifest["min_game_version"] = game
    base_version = json.loads((args.baselib / "BaseLib.json").read_bytes())["version"]
    required = next(d["min_version"] for d in manifest["dependencies"] if d["id"] == BASELIB)
    if base_version.lstrip("v") != required:
        raise ValueError(f"Expected BaseLib {required}, got {base_version}")
    version = manifest["version"]
    target = args.output / f"AIAdvisor-{version}-{branch}-v{game}-{label}.zip"
    files = {ADVISOR: {}, BASELIB: {}}
    index = dict(Version=version, GameVersion=game, BaseVersion=base_version, Platform=platform, Files=files)
    temp = target.with_suffix(".partial")
    with zipfile.ZipFile(temp, "w") as out:
        def add(mod, name, data):
            files[mod][name] = sha256(data).hexdigest()
            path = RESOURCE + mod + "/" + name
            if name.endswith(".pt"):
                with out.open(entry(path + ".planes"), "w") as dst:
                    for chunk in encode_weights(data):
                        dst.write(chunk)
            else:
                out.writestr(entry(path), data)

        for name, expected in sorted(payload.items()):
            if not include(name, windows, game):
                continue
            data = (args.workshop / "content" / name).read_bytes()
            if sha256(data).hexdigest() != expected:
                raise ValueError(f"Payload mismatch: {name}")
            if name == ADVISOR + ".json":
                data = (json.dumps(manifest, ensure_ascii=False, indent=2) + "\n").encode()
            if name == "spirenet/models/SHA256SUMS":
                weights = [line for line in data.splitlines(keepends=True)
                           if include("spirenet/models/" + line.split()[1].decode(), windows, game)]
                data = b"".join(weights)
            add(ADVISOR, name, data)
        installed = files[ADVISOR]
        runtime = "runtime" if windows else "runtime-osx-arm64"
        required_files = [ADVISOR + ext for ext in (".dll", ".json", ".pck", f"-{game}.bin")]
        if not all(name in installed for name in required_files + [runtime + ".pack", runtime + ".sha256"]):
            raise ValueError("Incomplete runtime or game adapter")
        if len(weights) != (5 if branch == "Stable" else 6):
            raise ValueError("Unexpected model count")
        for line in weights:
            digest, name = line.decode().split()
            if installed["spirenet/models/" + name] != digest:
                raise ValueError(name)
        for name in ("BaseLib.dll", "BaseLib.pck", "BaseLib.json",
                     "BaseLibCompatibilityHelper.dll", "BaseLibCompatibilityHelper.json"):
            add(BASELIB, name, (args.baselib / name).read_bytes())
        for name in ("Go.txt", "BaseLib.txt"):
            out.writestr(entry(RESOURCE + "许可/" + name), (args.licenses / name).read_bytes())
        out.writestr(entry(RESOURCE + "清单.json"), json.dumps(index, ensure_ascii=False, indent=2))
        guide = (SOURCE / "安装与使用.md").read_text(encoding="utf8")
        title = "正式版" if branch == "Stable" else "测试版"
        out.writestr(entry(RESOURCE + "安装与使用.md"), f"**本包适用于{title} v{game}，{label}。**\n\n" + guide)
        if windows:
            out.writestr(entry("安装或卸载.exe", True), binary.read_bytes())
        else:
            launcher = '#!/bin/sh\ncd -P -- "$(dirname -- "$0")" || exit 1\nexec "./安装资源/安装程序"\n'
            out.writestr(entry("安装或卸载.command", True), launcher)
            out.writestr(entry(RESOURCE + "安装程序", True), binary.read_bytes())
    temp.replace(target)
    print(target, flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("go", "workshop", "baselib", "licenses", "output"):
        parser.add_argument("--" + option, required=True, type=lambda value: Path(value).resolve())
    args = parser.parse_args()
    payload = json.loads((args.workshop / "payload.json").read_text(encoding="utf-8-sig"))
    args.output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as tmp, ThreadPoolExecutor(max_workers=4) as pool:
        jobs = []
        for platform, arch, label in PLATFORMS:
            binary = Path(tmp) / platform
            env = dict(os.environ, GOOS=platform, GOARCH=arch, CGO_ENABLED="0")
            subprocess.run([str(args.go), "build", "-trimpath", "-ldflags", "-s -w",
                            "-o", str(binary), "main.go"], cwd=SOURCE, env=env, check=True)
            for branch, game in BRANCHES:
                jobs.append(pool.submit(build, args, platform, label, binary, branch, game, payload))
        for job in jobs:
            job.result()


if __name__ == "__main__":
    main()
