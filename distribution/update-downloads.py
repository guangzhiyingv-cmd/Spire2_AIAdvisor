"""Verify full and update downloads against GitHub. Pass --write to refresh."""
import argparse
import json
from pathlib import Path
import re
from urllib.request import urlopen

ROOT = Path(__file__).resolve().parents[1]
REPO = "zyf072/Spire2_AIAdvisor"


def download_table(text, release):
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
    pattern = rf"AIAdvisor-{re.escape(version)}-(Stable|Beta)-(v[\d.]+)-(Windows-x64|macOS-Apple-Silicon)(-Update)?\.zip"
    for asset in release["assets"]:
        name = asset["name"]
        match = re.fullmatch(pattern, name)
        url = asset["browser_download_url"]
        if (not match or asset["state"] != "uploaded" or asset["size"] <= 0
                or url != f"https://github.com/{REPO}/releases/download/{tag}/{name}"
                or name not in hashes or asset.get("digest") != "sha256:" + hashes[name]):
            raise ValueError(f"Check release attachment and SHA256SUMS for {name}")
        branch, game, system, update = match.groups()
        kind = "更新包" if update else "完整包"
        packages[branch, system, bool(update)] = game, f"[{kind} {asset['size'] / 1e6:.1f} MB]({url})"
    if len(packages) != 8 or len(release["assets"]) != 8:
        raise ValueError("Expected four full installers and four updates")
    rows = ["| 游戏版本 | 系统 | 首次安装 | 已有模型 |", "| --- | --- | --- | --- |"]
    for branch, label in (("Stable", "正式版"), ("Beta", "测试版")):
        if len({game for (b, _, _), (game, _) in packages.items() if b == branch}) != 1:
            raise ValueError(f"Game versions differ for {branch}")
        for system, title in (("Windows-x64", "Windows x64"), ("macOS-Apple-Silicon", "Mac（Apple 芯片）")):
            game, full = packages[branch, system, False]
            _, update = packages[branch, system, True]
            rows.append(f"| {label} {game} | {title} | {full} | {update} |")
    return "\n".join(rows)


def replace_table(text, table):
    heading = text.index("## 下载与安装\n")
    start = text.index("| 游戏版本 |", heading)
    end = text.find("\n\n", start)
    if end == -1:
        end = len(text.rstrip())
    if not all(s.startswith("|") and s.endswith("|") for s in text[start:end].splitlines()):
        raise ValueError("Unexpected download table layout")
    return text[:start] + table + text[end:]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--write", action="store_true")
    args = parser.parse_args()
    path = ROOT / "README.md"
    text = path.read_text(encoding="utf-8")
    with urlopen(f"https://api.github.com/repos/{REPO}/releases/latest", timeout=30) as response:
        release = json.load(response)
    table = download_table(text, release)
    updated = replace_table(text, table)
    notes = ROOT / "docs" / release["tag_name"][1:] / "发布声明.md"
    announcement = notes.read_text(encoding="utf-8")
    revised = replace_table(announcement, table)
    if updated != text or revised != announcement:
        if not args.write:
            raise SystemExit("Download table is out of date. Run with --write.")
        path.write_text(updated, encoding="utf-8", newline="\n")
        notes.write_text(revised, encoding="utf-8", newline="\n")
    print(f"Verified four full packages and four updates for {release['tag_name']}")


if __name__ == "__main__":
    main()
