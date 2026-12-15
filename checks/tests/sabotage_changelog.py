"""Break a copy of checks/changelog.py one way and run test_changelog.py against it.

Exits non-zero when the tests catch the break, which is what the runner's --sabotage expects.
With no --mutation it tries every one and exits 1 if any break goes unnoticed.
The copy lives in a temporary directory; the repository's own files are never touched.
"""

import argparse
import os
import shutil
import subprocess
import sys
import tempfile

TESTS = os.path.dirname(os.path.abspath(__file__))
CHECKS = os.path.normpath(os.path.join(TESTS, ".."))
REPOSITORY = os.path.normpath(os.path.join(CHECKS, ".."))

MUTATIONS = {
    "drop-commit": (
        "    for commit_hash, subject, trailer_values in commits:\n",
        "    for commit_hash, subject, trailer_values in commits[:-1]:\n",
    ),
    "oldest-first": (
        "    for commit_hash, subject, trailer_values in commits:\n",
        "    for commit_hash, subject, trailer_values in reversed(commits):\n",
    ),
    "ignore-skip": (
        "    if override.lower() == SKIP_VALUE:\n",
        "    if False:\n",
    ),
    "check-accepts-anything": (
        "    if any(render_revision(repository, candidate) == written for candidate in candidates):\n",
        "    if True:\n",
    ),
}


def run_tests_on_mutant(mutation):
    anchor, replacement = MUTATIONS[mutation]
    with open(os.path.join(CHECKS, "changelog.py"), encoding="utf-8") as source_file:
        source = source_file.read()
    if source.count(anchor) != 1:
        raise SystemExit("mutation %s: anchor found %d times, expected once" % (mutation, source.count(anchor)))
    scratch = tempfile.mkdtemp(prefix="changelog-sabotage-")
    try:
        mutant_checks = os.path.join(scratch, "checks")
        os.makedirs(os.path.join(mutant_checks, "tests"))
        with open(os.path.join(mutant_checks, "changelog.py"), "w", encoding="utf-8", newline="\n") as mutant_file:
            mutant_file.write(source.replace(anchor, replacement))
        test_copy = os.path.join(mutant_checks, "tests", "test_changelog.py")
        shutil.copyfile(os.path.join(TESTS, "test_changelog.py"), test_copy)
        environment = dict(os.environ, CHANGELOG_REPOSITORY=REPOSITORY)
        completed = subprocess.run([sys.executable, test_copy], capture_output=True, text=True, env=environment)
        summary = " ".join(line for line in completed.stderr.splitlines() if line.startswith(("Ran ", "OK", "FAILED")))
        return completed.returncode, summary
    finally:
        shutil.rmtree(scratch, ignore_errors=True)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--mutation", choices=sorted(MUTATIONS), help="the one break to try (default: all)")
    arguments = parser.parse_args(argv)
    mutations = [arguments.mutation] if arguments.mutation else sorted(MUTATIONS)
    unnoticed = []
    for mutation in mutations:
        returncode, summary = run_tests_on_mutant(mutation)
        print("%-24s %s  %s" % (mutation, "caught" if returncode else "NOT CAUGHT", summary))
        if returncode == 0:
            unnoticed.append(mutation)
    if arguments.mutation:
        return 0 if unnoticed else 1
    return 1 if unnoticed else 0


if __name__ == "__main__":
    sys.exit(main())
