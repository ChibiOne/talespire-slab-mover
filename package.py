"""Build the Thunderstore package: dist/<team>-SlabMover-<version>.zip.

    python3 package.py [--team Gamemastery]

Build the plugin first (cd src && dotnet build -c Release). The zip holds what Thunderstore asks for at its root --
manifest.json, icon.png (256x256), README.md -- plus CHANGELOG.md, LICENSE, SlabMover.dll and the side panel (symbiote/SlabMover, which the plugin installs
in TaleSpire's Symbiotes folder), which r2modman puts in BepInEx/plugins/<team>-SlabMover/. The checks below are Thunderstore's own upload rules, so a bad package fails here
rather than on the upload page.
"""
import argparse
import json
import re
import struct
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent
DLL = ROOT / "src/bin/Release/net472/SlabMover.dll"
SOURCE = ROOT / "src/SlabMoverPlugin.cs"
PANEL = ROOT / "symbiote/SlabMover"


def png_size(path: Path) -> tuple[int, int]:
    head = path.read_bytes()[:24]
    if head[:8] != b"\x89PNG\r\n\x1a\n":
        sys.exit(f"{path} is not a PNG")
    return struct.unpack(">II", head[16:24])


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--team", default="Gamemastery", help="the Thunderstore team (namespace) it is uploaded under")
    team = ap.parse_args().team

    manifest = json.loads((ROOT / "package/manifest.json").read_text(encoding="utf-8"))
    name, version = manifest["name"], manifest["version_number"]
    problems = []
    if not re.fullmatch(r"[A-Za-z0-9_]+", name):
        problems.append(f"name {name!r}: letters, digits and underscores only")
    if not re.fullmatch(r"\d+\.\d+\.\d+", version):
        problems.append(f"version {version!r}: must be major.minor.patch")
    if len(manifest["description"]) > 250:
        problems.append(f"description is {len(manifest['description'])} characters (250 at most)")
    for dep in manifest["dependencies"]:
        if not re.fullmatch(r"[A-Za-z0-9_]+-[A-Za-z0-9_]+-\d+\.\d+\.\d+", dep):
            problems.append(f"dependency {dep!r}: must be Team-Name-major.minor.patch")
    if png_size(ROOT / "package/icon.png") != (256, 256):
        problems.append("icon.png must be 256x256")
    source = SOURCE.read_text(encoding="utf-8")
    if f'Version = "{version}"' not in source:
        problems.append(f"manifest says {version} but SlabMoverPlugin.cs says otherwise: bump both")
    panel = json.loads((PANEL / "manifest.json").read_text(encoding="utf-8"))
    if panel.get("version") != version:
        problems.append(f"the panel's manifest.json says {panel.get('version')}, not {version}: bump it too")
    if not DLL.exists():
        problems.append(f"no {DLL.relative_to(ROOT)}: build it first (cd src && dotnet build -c Release)")
    elif DLL.stat().st_mtime < max(f.stat().st_mtime for f in (ROOT / "src").glob("*.cs")):
        problems.append("SlabMover.dll is older than the source: rebuild it")
    if problems:
        sys.exit("not packaged:\n  " + "\n  ".join(problems))

    out = ROOT / "dist" / f"{team}-{name}-{version}.zip"
    out.parent.mkdir(exist_ok=True)
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
        z.write(ROOT / "package/manifest.json", "manifest.json")
        z.write(ROOT / "package/icon.png", "icon.png")
        for f in ("README.md", "CHANGELOG.md", "LICENSE"):
            z.write(ROOT / f, f)
        z.write(DLL, "SlabMover.dll")
        # the panel, without connection.js (the plugin writes each install's own, with its token)
        for f in sorted(PANEL.rglob("*")):
            if f.is_file() and f.name != "connection.js":
                z.write(f, f"symbiote/SlabMover/{f.relative_to(PANEL).as_posix()}")
    print(out)


if __name__ == "__main__":
    main()
