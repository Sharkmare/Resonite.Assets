"""Writes golden.json and to_dds.json for the image commands of `resonite-assets`.

golden.json is what `image decode` and `image atlas` print for every image fixture. to_dds.json is what `image to-dds`
writes for each case in DDS_CASES: the exit code, the hash of the file and what `image decode` prints for it. The values
come from the .NET command line, whose readers and writers the .NET tests hold to the fixtures, so the other languages
are checked against them. A file the reader refuses is recorded as refused.

    python fixtures/image_decode/write_golden.py [--command dotnet --command path/to/resonite-assets.dll]
"""

import argparse
import hashlib
import json
import subprocess
import sys
import tempfile
from pathlib import Path

FIXTURES = Path(__file__).resolve().parents[1]
REPOSITORY = FIXTURES.parent
DEFAULT_COMMAND = ["dotnet", str(REPOSITORY / "dotnet/src/Resonite.Assets.Cli/bin/Release/net11.0/resonite-assets.dll")]
IMAGE_FOLDERS = ("apng", "dds", "gif", "jpeg", "pngsuite", "webp")
IMAGE_EXTENSIONS = (".png", ".jpg", ".jpeg", ".gif", ".webp", ".dds")
REFUSED_EXIT = 1
MISUSED_EXIT = 2
FIRST_JPEG = "jpeg/" + sorted(path.name for path in (FIXTURES / "jpeg").glob("*.jpg"))[0]
FIRST_GIF = "gif/" + sorted(path.name for path in (FIXTURES / "gif").glob("*.gif"))[0]
FIRST_WEBP = "webp/" + sorted(path.name for path in (FIXTURES / "webp").glob("*.webp"))[0]
# Each case: an input fixture and the options after the output path, in file order.
DDS_CASES = [
    ("rgba8 default", "pngsuite/basn6a08.png", []),
    ("rgba8 kaiser with coverage", "pngsuite/basn6a08.png", ["--filter", "kaiser", "--alpha-cutoff", "0.3"]),
    ("rgba8 stored as half floats", "pngsuite/basn6a08.png", ["--storage", "rgba16f", "--filter", "catmull-rom"]),
    ("rgb8 lanczos linear clamped", "pngsuite/basn2c08.png", ["--filter", "lanczos", "--colour-space", "linear", "--edge", "clamp"]),
    ("rgb8 normal map", "pngsuite/basn2c08.png", ["--filter", "mitchell", "--normal-map"]),
    ("gray8 gaussian", "pngsuite/basn0g08.png", ["--filter", "gaussian"]),
    ("gray8 nearest", "pngsuite/basn0g08.png", ["--filter", "nearest"]),
    ("rgba16 needs full floats", "pngsuite/basn6a16.png", ["--filter", "b-spline"]),
    ("rgb16 linear filter", "pngsuite/basn2c16.png", ["--filter", "linear"]),
    ("jpeg", FIRST_JPEG, []),
    ("gif", FIRST_GIF, ["--filter", "box"]),
    ("webp", FIRST_WEBP, ["--filter", "kaiser"]),
    ("storage too small for 16 bits", "pngsuite/basn6a16.png", ["--storage", "bgra8"]),
    ("unknown filter", "pngsuite/basn6a08.png", ["--filter", "sinc"]),
    ("alpha cutoff of zero", "pngsuite/basn6a08.png", ["--alpha-cutoff", "0"]),
    ("option with no value", "pngsuite/basn6a08.png", ["--edge"]),
    ("input that is no image", "dds/cases.json", []),
]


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
    if entry["decode"].get("animated"):
        atlas = run(command, ["image", "atlas", str(path)])
        if atlas.returncode == 0:
            entry["atlas"] = json.loads(atlas.stdout)
    return entry


def dds_entry(command, name, source, options, scratch):
    target = scratch / "out.dds"
    target.unlink(missing_ok=True)
    written = run(command, ["image", "to-dds", str(FIXTURES / source), str(target), *options])
    entry = {"name": name, "input": source, "options": options, "exit": written.returncode}
    if written.returncode == 0:
        entry["sha256"] = hashlib.sha256(target.read_bytes()).hexdigest()
        entry["decode"] = json.loads(run(command, ["image", "decode", str(target)]).stdout)
    elif written.returncode not in (REFUSED_EXIT, MISUSED_EXIT):
        raise SystemExit(f"{name}: exit {written.returncode}: {written.stderr.strip()}")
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
    with tempfile.TemporaryDirectory() as folder:
        cases = [dds_entry(command, name, source, options, Path(folder)) for name, source, options in DDS_CASES]
    (arguments.out.parent / "to_dds.json").write_text(json.dumps(cases, indent=1) + "\n", encoding="utf-8", newline="\n")
    print(f"{len(golden)} files, {refused} refused, {len(cases)} to-dds cases", file=sys.stderr)


if __name__ == "__main__":
    main()
