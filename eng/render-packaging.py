#!/usr/bin/env python3
"""Render the Homebrew formula and winget manifests for a release.

Usage: eng/render-packaging.py --version 1.0.0 --sums dist/SHA256SUMS.txt --out packages
Reads `sha256  amr-<version>-<rid>.<ext>` lines produced by the release workflow.
"""
import argparse
import datetime
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
RIDS = ["osx-arm64", "osx-x64", "linux-arm64", "linux-x64", "win-x64", "win-arm64"]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--version", required=True)
    parser.add_argument("--sums", required=True, type=pathlib.Path)
    parser.add_argument("--out", required=True, type=pathlib.Path)
    args = parser.parse_args()

    if not re.fullmatch(r"\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?", args.version):
        sys.exit(f"invalid version: {args.version!r}")

    shas = {}
    for line in args.sums.read_text().splitlines():
        match = re.fullmatch(r"([0-9a-f]{64})\s+\*?amr-(?P<v>[^-]+(?:-[^-]+)*?)-(?P<rid>(?:osx|linux|win)-(?:x64|arm64))\.(?:tar\.gz|zip)", line.strip())
        if match and match.group("v") == args.version:
            shas[match.group("rid")] = match.group(1)

    missing = [rid for rid in RIDS if rid not in shas]
    if missing:
        sys.exit(f"missing checksums for: {', '.join(missing)}")

    values = {"VERSION": args.version, "DATE": datetime.date.today().isoformat()}
    values.update({f"SHA_{rid}": sha for rid, sha in shas.items()})

    def render(template: pathlib.Path, target: pathlib.Path) -> None:
        text = template.read_text()
        text = re.sub(r"\{\{([A-Za-z0-9_-]+)\}\}", lambda m: values[m.group(1)], text)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text)
        print(f"wrote {target}")

    render(ROOT / "packaging/homebrew/amr-cli.rb.tmpl", args.out / "homebrew/amr-cli.rb")
    for template in sorted((ROOT / "packaging/winget").glob("*.tmpl")):
        render(template, args.out / "winget" / template.name.removesuffix(".tmpl"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
