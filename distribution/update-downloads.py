"""Verify the four homepage downloads against GitHub. Pass --write to refresh."""
import argparse
import json
from pathlib import Path
import re
from urllib.request import urlopen

ROOT = Path(__file__).resolve().parents[1]
REPO = "zyf072/Spire2_AIAdvisor"


def refresh(text, release):
    tag = release["tag_name"]
    if not re.fullmatch(r"v\d+\.\d+\.\d+", tag):
        raise ValueError(f"Unexpected tag {tag}")
    version = tag[1:]
    docs = ROOT / "docs" / version
    history = text.split("\n## 版本更新\n", 1)[1]
    first = next(line for line in history.splitlines() if line.startswith("| ") and "(docs/" in line)
    if (not first.startswith(f"| {version} |") or f"(docs/{version}/README.md)" not in first
            or not (docs / "README.md").is_file()):
        raise ValueError(f"Add the version page and history row for {tag} first")
    sums = (docs / "SHA256SUMS").read_text(encoding="utf-8").splitlines()
    hashes = {name: digest for digest, name in (s.split() for s in sums if s.strip())}
    packages = {}
    pattern = rf"AIAdvisor-{re.escape(version)}-(Stable|Beta)-(v[\d.]+)-(Windows-x64|macOS-Apple-Silicon)\.zip"
    for asset in release["assets"]:
        name = asset["name"]
        match = re.fullmatch(pattern, name)
        url = asset["browser_download_url"]
        if (not match or asset["state"] != "uploaded" or asset["size"] <= 0
                or url != f"https://github.com/{REPO}/releases/download/{tag}/{name}"
                or name not in hashes or asset.get("digest") != "sha256:" + hashes[name]):
            raise ValueError(f"Check release attachment and SHA256SUMS for {name}")
        branch, game, system = match.groups()
        packages[branch, system] = game, f"[下载 {asset['size'] / 1e6:.1f} MB]({url})"
    if len(packages) != 4 or len(release["assets"]) != 4:
        raise ValueError("Expected four distinct installers")
    rows = ["| 游戏版本 | Windows x64 | Mac（Apple 芯片） |", "| --- | --- | --- |"]
    for branch, label in (("Stable", "正式版"), ("Beta", "测试版")):
        game, win = packages[branch, "Windows-x64"]
        mac_game, mac = packages[branch, "macOS-Apple-Silicon"]
        if game != mac_game:
            raise ValueError(f"Game versions differ for {branch}")
        rows.append(f"| {label} {game} | {win} | {mac} |")
    start = text.index("## 下载与安装\n\n") + len("## 下载与安装\n\n")
    end = text.index("\n\n", start)
    if not all(s.startswith("|") and s.endswith("|") for s in text[start:end].splitlines()):
        raise ValueError("Unexpected download table layout")
    return text[:start] + "\n".join(rows) + text[end:]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--write", action="store_true")
    args = parser.parse_args()
    path = ROOT / "README.md"
    text = path.read_text(encoding="utf-8")
    with urlopen(f"https://api.github.com/repos/{REPO}/releases/latest", timeout=30) as response:
        release = json.load(response)
    updated = refresh(text, release)
    if updated != text:
        if not args.write:
            raise SystemExit("Download table is out of date. Run with --write.")
        path.write_text(updated, encoding="utf-8", newline="\n")
    print(f"Verified four installers for {release['tag_name']}")


if __name__ == "__main__":
    main()
