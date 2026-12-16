"""Writes golden.json: what `resonite-assets image decode` and `image atlas` print for every image fixture.

The values come from the .NET command line, whose readers the .NET tests hold to the fixtures' expected pixels, so the
other languages are checked against them. A file the reader refuses is recorded as refused.

    python fixtures/image_decode/write_golden.py [--command dotnet --command path/to/resonite-assets.dll]
"""

import argparse
import json
import subprocess
import sys
from pathlib import Path

FIXTURES = Path(__file__).resolve().parents[1]
REPOSITORY = FIXTURES.parent
DEFAULT_COMMAND = ["dotnet", str(REPOSITORY / "dotnet/src/Resonite.Assets.Cli/bin/Release/net11.0/resonite-assets.dll")]
IMAGE_FOLDERS = ("apng", "gif", "jpeg", "pngsuite", "webp")
IMAGE_EXTENSIONS = (".png", ".jpg", ".jpeg", ".gif", ".webp")
REFUSED_EXIT = 1


def image_files():
    for folder in IMAGE_FOLDERS:
        for path in sorted((FIXTURES / folder).iterdir()):
            if path.suffix.lower() in IMAGE_EXTENSIONS:
                yield path


def run(command, arguments):
    return subprocess.run([*command, *arguments], capture_output=True, text=True, encoding="utf-8", check=False)


def golden_entry(command, path):
    decoded = run(command, ["image", "decode", str(path)])
    if decoded.returncode == REFUSED_EXIT:
        return {"refused": True}
    if decoded.returncode != 0:
        raise SystemExit(f"{path}: exit {decoded.returncode}: {decoded.stderr.strip()}")
    entry = {"decode": json.loads(decoded.stdout)}
    if entry["decode"]["animated"]:
        atlas = run(command, ["image", "atlas", str(path)])
        if atlas.returncode == 0:
            entry["atlas"] = json.loads(atlas.stdout)
    return entry


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--command", action="append", help="one word of the command line, repeated")
    parser.add_argument("--out", type=Path, default=Path(__file__).resolve().parent / "golden.json")
    arguments = parser.parse_args()
    command = arguments.command or DEFAULT_COMMAND
    golden = {path.relative_to(FIXTURES).as_posix(): golden_entry(command, path) for path in image_files()}
    arguments.out.write_text(json.dumps(golden, indent=1, sort_keys=True) + "\n", encoding="utf-8", newline="\n")
    refused = sum(1 for entry in golden.values() if entry.get("refused"))
    print(f"{len(golden)} files, {refused} refused", file=sys.stderr)


if __name__ == "__main__":
    main()
