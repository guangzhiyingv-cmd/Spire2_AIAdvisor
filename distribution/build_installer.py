"""Build both offline Chinese installer archives from the mod distribution inputs."""
import argparse
from hashlib import sha256
from pathlib import Path
import json
import os
import subprocess
import tempfile
import zipfile

from package import ROOT, package

SOURCE = ROOT / "distribution/installer"
RESOURCE = "安装资源/"
ADVISOR = "AlphaDefectAdvisor"
BASELIB = "BaseLib"
PLATFORMS = (("windows", "amd64", "Windows-x64"), ("darwin", "arm64", "macOS-Apple-Silicon"))


def entry(name, executable=False):
    info = zipfile.ZipInfo(name)
    info.create_system = 3
    info.external_attr = (0o100755 if executable else 0o100644) << 16
    # The runtime is an inner ZIP. Model checkpoints still compress well.
    info.compress_type = zipfile.ZIP_STORED if name.endswith((".pack", ".gz")) else zipfile.ZIP_DEFLATED
    return info


def build(args, platform, arch, label, tmp):
    manifest = json.loads((ROOT / (ADVISOR + ".json")).read_bytes())
    base_version = json.loads((args.baselib / "BaseLib.json").read_bytes())["version"]
    required = next(d["min_version"] for d in manifest["dependencies"] if d["id"] == "BaseLib")
    if base_version.lstrip("v") != required:
        raise ValueError(f"Expected BaseLib {required}, got {base_version}")
    version = manifest["version"]
    name = f"AI决策学习-{version}-{label}-中文安装包.zip"
    mod_zip = tmp / "mod.zip"
    package(ROOT / f"release/AI决策学习-2.5.0-{label}.zip",
            ROOT / "bin/Release/net9.0/AlphaDefectAdvisor.dll",
            ROOT / "release/AlphaDefectAdvisor.pck", mod_zip)
    windows = platform == "windows"
    binary = tmp / ("安装程序.exe" if windows else "安装程序")
    subprocess.run([str(args.go), "build", "-trimpath", "-ldflags", "-s -w", "-o", str(binary), "main.go"],
                   cwd=SOURCE, env={**os.environ, "GOOS": platform, "GOARCH": arch, "CGO_ENABLED": "0"}, check=True)
    owned = {ADVISOR: {}, BASELIB: {}}
    target = ROOT / "release" / name
    with zipfile.ZipFile(tmp / name, "w") as out:
        def put_file(component, relative, file):
            checksum = sha256()
            with out.open(entry(RESOURCE + component + "/" + relative), "w") as dest:
                while block := file.read(2**20):
                    checksum.update(block)
                    dest.write(block)
            owned[component][relative] = checksum.hexdigest()

        with zipfile.ZipFile(mod_zip) as mod:
            for member in mod.infolist():
                component, relative = member.filename.split("/", 1)
                assert component == ADVISOR
                with mod.open(member) as file:
                    put_file(component, relative, file)
        for line in (ROOT / "spirenet/models/SHA256SUMS").read_text().splitlines():
            expected, filename = line.split()
            assert owned[ADVISOR]["spirenet/models/" + Path(filename).name] == expected
        for filename in ("BaseLib.dll", "BaseLib.pck", "BaseLib.json",
                         "BaseLibCompatibilityHelper.dll", "BaseLibCompatibilityHelper.json"):
            with (args.baselib / filename).open("rb") as file:
                put_file(BASELIB, filename, file)
        license = args.go.parent.parent / "LICENSE"
        out.write(license, RESOURCE + "许可/Go.txt")
        out.write(SOURCE / "BaseLib-LICENSE.txt", RESOURCE + "许可/BaseLib.txt")
        out.write(SOURCE / "安装与使用.md", RESOURCE + "安装与使用.md")
        index = dict(Version=version, BaseVersion=base_version, Platform=platform, Files=owned)
        out.writestr(entry(RESOURCE + "清单.json"), json.dumps(index, ensure_ascii=False).encode("utf8"))
        if windows:
            out.writestr(entry("安装或卸载.exe", True), binary.read_bytes())
        else:
            out.writestr(entry(RESOURCE + binary.name, True), binary.read_bytes())
            launcher = '#!/bin/sh\ncd -P -- "$(dirname -- "$0")" || exit 1\nexec "./安装资源/安装程序"\n'
            out.writestr(entry("安装或卸载.command", True), launcher.encode("utf8"))
    os.replace(tmp / name, target)
    print(target, flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--go", required=True, type=Path)
    parser.add_argument("--baselib", required=True, type=Path)
    args = parser.parse_args()
    for platform, arch, label in PLATFORMS:
        with tempfile.TemporaryDirectory(dir=ROOT / "release") as temp:
            build(args, platform, arch, label, Path(temp))
