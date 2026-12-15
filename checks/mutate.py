"""Shows that a test set can fail: applies each mutation in a set to the source, runs the set's command, and expects it to fail.

A mutation set is a JSON file:

    {"command": ["dotnet", "test", "{root}/dotnet/tests/...csproj", "--filter", "..."],
     "mutations": [{"name": "...", "file": "dotnet/src/...cs", "find": "exact text", "replace": "broken text"}]}

Each "find" must occur exactly once in its file. The file is restored after every mutation, also when the run is
interrupted. Exit 0 when every mutation made the command fail; 1 when one survived.

    python checks/mutate.py checks/mutations/png.json [--only NAME]
"""

import argparse
import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def in_line_endings_of(source, text):
    """The text with the source's line endings, so a find written with \\n also matches a CRLF file."""
    return text.replace("\n", "\r\n") if "\r\n" in source else text


def load_set(path):
    mutation_set = json.loads(Path(path).read_text(encoding="utf-8"))
    for mutation in mutation_set["mutations"]:
        source = (ROOT / mutation["file"]).read_bytes().decode("utf-8")
        count = source.count(in_line_endings_of(source, mutation["find"]))
        if count != 1:
            raise SystemExit(f"{mutation['name']}: its find text occurs {count} times in {mutation['file']}, not once")
    return mutation_set


def command_for(mutation_set):
    return [part.replace("{root}", str(ROOT)) for part in mutation_set["command"]]


def run_command(command):
    completed = subprocess.run(command, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace")
    return completed.returncode, completed.stdout[-2000:]


def try_mutation(mutation, command):
    path = ROOT / mutation["file"]
    original = path.read_bytes()
    try:
        text = original.decode("utf-8")
        find, replace = (in_line_endings_of(text, mutation[key]) for key in ("find", "replace"))
        path.write_bytes(text.replace(find, replace).encode("utf-8"))
        return run_command(command)
    finally:
        path.write_bytes(original)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("mutation_set")
    parser.add_argument("--only", help="run only the mutation with this name")
    arguments = parser.parse_args()
    mutation_set = load_set(arguments.mutation_set)
    command = command_for(mutation_set)
    baseline, output = run_command(command)
    if baseline != 0:
        print(output)
        print("the command fails before any mutation; nothing to show")
        return 1
    survivors = []
    selected = [m for m in mutation_set["mutations"] if arguments.only in (None, m["name"])]
    for mutation in selected:
        exit_code, output = try_mutation(mutation, command)
        caught = exit_code != 0
        print(f"{'caught  ' if caught else 'SURVIVED'} {mutation['name']}")
        if not caught:
            survivors.append(mutation["name"])
    print(f"{len(selected) - len(survivors)} of {len(selected)} mutations caught")
    return 1 if survivors else 0


if __name__ == "__main__":
    sys.exit(main())
