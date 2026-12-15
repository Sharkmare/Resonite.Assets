"""Write CHANGELOG.md from the commit history.

Every first-parent commit is one line, its subject and short hash, under the
newest version tag that contains it, or under Unreleased when no tag does.
A commit message trailer changes that:

    Changelog: skip            leaves the commit out
    Changelog: <other text>    prints the text in place of the subject

A file cannot list the commit that writes it, so --check accepts a
CHANGELOG.md that matches either HEAD or HEAD's parent.
"""

import argparse
import os
import re
import subprocess
import sys

ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
CHANGELOG_NAME = "CHANGELOG.md"
TRAILER_KEY = "Changelog"
SKIP_VALUE = "skip"
UNRELEASED = "Unreleased"
SHORT_HASH_LENGTH = 7
VERSION_TAG = re.compile(r"^v?(\d+)\.(\d+)\.(\d+)$")
FIELD_SEPARATOR = "\x1f"
RECORD_SEPARATOR = "\x1e"
HEADER = (
    "# Changelog\n"
    "\n"
    "Written from the commit history by `python checks/changelog.py --write`.\n"
    "Do not edit it by hand: [CONTRIBUTING.md](CONTRIBUTING.md#changelog) says how a commit changes its line.\n"
)


class ChangelogError(Exception):
    pass


def run_git(repository, *arguments):
    completed = subprocess.run(
        ["git", "-C", repository, *arguments],
        capture_output=True,
        text=True,
        encoding="utf-8",
    )
    if completed.returncode != 0:
        raise ChangelogError("git %s failed: %s" % (" ".join(arguments), completed.stderr.strip()))
    return completed.stdout


def version_key(tag):
    match = VERSION_TAG.match(tag)
    return tuple(int(part) for part in match.groups())


def version_tags_by_commit(repository, revision):
    """Map each commit hash to the highest version tag on it, for tags reachable from revision."""
    listing = run_git(repository, "tag", "--merged", revision, "--format=%(refname:short)%09%(objectname)%09%(*objectname)")
    tags_by_commit = {}
    for line in listing.splitlines():
        tag, object_hash, peeled_hash = (line.split("\t") + ["", ""])[:3]
        if not VERSION_TAG.match(tag):
            continue
        commit_hash = peeled_hash or object_hash
        current = tags_by_commit.get(commit_hash)
        if current is None or version_key(tag) > version_key(current):
            tags_by_commit[commit_hash] = tag
    return tags_by_commit


def read_commits(repository, revision):
    """First-parent commits from revision back to the root, newest first, as (hash, subject, trailer values)."""
    log_format = FIELD_SEPARATOR.join(["%H", "%s", "%(trailers:key=" + TRAILER_KEY + ",valueonly,separator=%x1f)"]) + RECORD_SEPARATOR
    output = run_git(repository, "log", "--first-parent", "--format=" + log_format, revision, "--")
    commits = []
    for record in output.split(RECORD_SEPARATOR):
        record = record.strip("\n")
        if not record:
            continue
        commit_hash, subject, *trailer_values = record.split(FIELD_SEPARATOR)
        commits.append((commit_hash, subject, [value.strip() for value in trailer_values if value.strip()]))
    return commits


def changelog_line(subject, trailer_values):
    """The line a commit prints, or None when its last Changelog trailer says skip."""
    if not trailer_values:
        return subject
    override = trailer_values[-1]
    if override.lower() == SKIP_VALUE:
        return None
    return override


def build_sections(commits, tags_by_commit, release_name=None):
    """Group commits under version headings, newest first: [(heading, [(short hash, line)])]."""
    sections = [(release_name or UNRELEASED, [])]
    for commit_hash, subject, trailer_values in commits:
        tag = tags_by_commit.get(commit_hash)
        if tag is not None:
            sections.append((tag, []))
        line = changelog_line(subject, trailer_values)
        if line is not None:
            sections[-1][1].append((commit_hash[:SHORT_HASH_LENGTH], line))
    return [(heading, entries) for heading, entries in sections if entries]


def render(sections):
    parts = [HEADER]
    for heading, entries in sections:
        parts.append("\n## %s\n\n" % heading)
        parts.extend("- %s (%s)\n" % (line, short_hash) for short_hash, line in entries)
    return "".join(parts)


def render_revision(repository, revision, release_name=None):
    tags_by_commit = version_tags_by_commit(repository, revision)
    if release_name is not None:
        if not VERSION_TAG.match(release_name):
            raise ChangelogError("%s is not a version such as v0.2.0" % release_name)
        if release_name in tags_by_commit.values():
            raise ChangelogError("%s is already a tag" % release_name)
    return render(build_sections(read_commits(repository, revision), tags_by_commit, release_name))


def release_notes(repository, tag):
    """The lines of one tag's section, for a GitHub release body."""
    sections = build_sections(read_commits(repository, tag), version_tags_by_commit(repository, tag))
    for heading, entries in sections:
        if heading == tag:
            return "".join("- %s (%s)\n" % (line, short_hash) for short_hash, line in entries)
    raise ChangelogError("tag %s has no section; is it a version tag with commits of its own?" % tag)


def has_parent(repository, revision):
    return len(run_git(repository, "rev-list", "--parents", "-n", "1", revision).split()) > 1


def check(repository, changelog_path, revision):
    """Return a list of problems; empty when the file matches revision or its parent."""
    if not os.path.exists(changelog_path):
        return ["%s does not exist; run python checks/changelog.py --write" % changelog_path]
    with open(changelog_path, encoding="utf-8") as changelog_file:
        written = changelog_file.read().replace("\r\n", "\n")
    candidates = [revision]
    if has_parent(repository, revision):
        candidates.append(revision + "^")
    if any(render_revision(repository, candidate) == written for candidate in candidates):
        return []
    expected = render_revision(repository, revision)
    expected_lines = set(expected.splitlines())
    written_lines = set(written.splitlines())
    problems = ["%s does not match %s or its parent; run python checks/changelog.py --write" % (CHANGELOG_NAME, revision)]
    problems += ["missing: %s" % line for line in expected.splitlines() if line not in written_lines]
    problems += ["not in history: %s" % line for line in written.splitlines() if line not in expected_lines]
    if len(problems) == 1:
        problems.append("every line is present, in another order")
    return problems


def parse_arguments(argv):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--write", action="store_true", help="write CHANGELOG.md for --revision")
    action.add_argument("--check", action="store_true", help="fail when CHANGELOG.md matches neither --revision nor its parent")
    action.add_argument("--stdout", action="store_true", help="print the changelog for --revision")
    action.add_argument("--release-notes", metavar="TAG", help="print the lines of one version tag's section")
    parser.add_argument("--revision", default="HEAD", help="commit to read history from (default HEAD)")
    parser.add_argument("--release", metavar="VERSION", help="with --write or --stdout, head the untagged commits VERSION instead of Unreleased, for the commit that will carry the tag")
    parser.add_argument("--repository", default=ROOT, help="repository to read (default: the one holding this script)")
    parser.add_argument("--output", help="changelog path (default: CHANGELOG.md at the repository root)")
    return parser.parse_args(argv)


def main(argv=None):
    arguments = parse_arguments(argv)
    changelog_path = arguments.output or os.path.join(arguments.repository, CHANGELOG_NAME)
    try:
        if arguments.release_notes:
            sys.stdout.write(release_notes(arguments.repository, arguments.release_notes))
        elif arguments.check:
            problems = check(arguments.repository, changelog_path, arguments.revision)
            for problem in problems:
                print(problem, file=sys.stderr)
            return 1 if problems else 0
        else:
            text = render_revision(arguments.repository, arguments.revision, arguments.release)
            if arguments.stdout:
                sys.stdout.write(text)
            else:
                with open(changelog_path, "w", encoding="utf-8", newline="\n") as changelog_file:
                    changelog_file.write(text)
    except ChangelogError as error:
        print(error, file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
