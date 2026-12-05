"""Create the Windows installer. Restore byte order before checking original SHA-256."""
import argparse
import hashlib
import json
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED, ZIP_STORED

HERE = Path(__file__).resolve().parent
PREFIX = "安装资源/"
MOD = "AlphaDefectAdvisor"


def main():
    p = argparse.ArgumentParser()
    p.add_argument("base", type=Path, help="Previous Windows installer ZIP providing licenses and manifest template")
    p.add_argument("--baselib", type=Path, help="Directory containing BaseLib and its compatibility helper")
    p.add_argument("mod", type=Path, help="full Windows mod ZIP")
    p.add_argument("exe", type=Path)
    p.add_argument("output", type=Path)
    args = p.parse_args()
    temp = args.output.with_suffix(".partial")
    with ZipFile(args.base) as base, ZipFile(args.mod) as mod, ZipFile(temp, "w", ZIP_DEFLATED, compresslevel=7) as out:
        index = json.loads(base.read(PREFIX+"清单.json"))
        manifest = json.loads(mod.read(MOD+"/"+MOD+".json"))
        index["Version"] = manifest["version"]
        required = next(d["min_version"] for d in manifest["dependencies"] if d["id"] == "BaseLib")
        def dependency(name):
            return (args.baselib/name).read_bytes() if args.baselib else base.read(PREFIX+"BaseLib/"+name)
        lib = json.loads(dependency("BaseLib.json"))
        helper = json.loads(dependency("BaseLibCompatibilityHelper.json"))
        if (lib["id"] != "BaseLib" or helper["id"] != "BaseLibCompatibilityHelper" or
                lib["version"].lstrip("v") != required):
            raise ValueError(f"Expected BaseLib {required} and compatibility helper. Supply --baselib.")
        index["BaseVersion"] = lib["version"]
        index["Files"]["BaseLib"] = {}
        for name in ("BaseLib.json","BaseLib.dll","BaseLib.pck","BaseLibCompatibilityHelper.json","BaseLibCompatibilityHelper.dll"):
            data = dependency(name)
            if not data:
                raise ValueError(name)
            index["Files"]["BaseLib"][name] = hashlib.sha256(data).hexdigest()
            out.writestr(PREFIX+"BaseLib/"+name, data)
        index["Files"][MOD] = {}
        out.write(args.exe, "安装或卸载.exe")
        out.write(HERE/"installer/安装与使用.md", PREFIX+"安装与使用.md")
        for name in base.namelist():
            if name.startswith(PREFIX+"许可/"):
                out.writestr(name, base.read(name))
        for name in mod.namelist():
            rel = name.split("/",1)[1]
            digest = hashlib.sha256()
            planes = rel.startswith("spirenet/models/") and rel.endswith(".pt")
            target = PREFIX+name+(".planes" if planes else "")
            if rel == "runtime.pack":
                data = mod.read(name)
                digest.update(data)
                out.writestr(target, data, compress_type=ZIP_STORED)
            else:
                with mod.open(name) as source, out.open(target,"w") as dest:
                    while block := source.read(1<<20):
                        digest.update(block)
                        # Group equal byte positions in each float. Handles headers and odd tails too.
                        dest.write(b"".join(block[i::4] for i in range(4)) if planes else block)
            index["Files"][MOD][rel] = digest.hexdigest()
        out.writestr(PREFIX+"清单.json", json.dumps(index, ensure_ascii=False, indent=2))
    with ZipFile(temp) as check:
        if (bad := check.testzip()) is not None:
            raise ValueError(bad)
    temp.replace(args.output)
    print(args.output.name,args.output.stat().st_size)


if __name__ == "__main__":
    main()
