"""Tests for checks/changelog.py, on throwaway repositories and on this repository's own history."""

import importlib.util
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

CHECKS = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
# sabotage_changelog.py runs these tests on a broken copy of the generator outside the repository, so it names the history to read.
REPOSITORY = os.environ.get("CHANGELOG_REPOSITORY") or os.path.normpath(os.path.join(CHECKS, ".."))

spec = importlib.util.spec_from_file_location("changelog", os.path.join(CHECKS, "changelog.py"))
changelog = importlib.util.module_from_spec(spec)
spec.loader.exec_module(changelog)

ENTRY_LINE = re.compile(r"^- (.*) \(([0-9a-f]+)\)$")
GIT_IDENTITY = ["-c", "user.name=Changelog Test", "-c", "user.email=changelog@test.invalid", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false"]


def git(repository, *arguments):
    return subprocess.run(
        ["git", "-C", repository, *GIT_IDENTITY, *arguments],
        check=True, capture_output=True, text=True, encoding="utf-8",
    ).stdout


def entries(text):
    """(line, short hash) of every entry, in file order."""
    return [match.groups() for match in map(ENTRY_LINE.match, text.splitlines()) if match]


def headings(text):
    return [line[3:] for line in text.splitlines() if line.startswith("## ")]


class ScratchRepository(unittest.TestCase):
    def setUp(self):
        self.repository = tempfile.mkdtemp(prefix="changelog-test-")
        git(self.repository, "init", "-q", "-b", "main")
        self.changelog_path = os.path.join(self.repository, changelog.CHANGELOG_NAME)

    def tearDown(self):
        shutil.rmtree(self.repository, ignore_errors=True)

    def commit(self, message):
        git(self.repository, "commit", "-q", "--allow-empty", "-m", message)
        return git(self.repository, "rev-parse", "HEAD").strip()

    def render(self, revision="HEAD", release_name=None):
        return changelog.render_revision(self.repository, revision, release_name)

    def write(self, text):
        with open(self.changelog_path, "w", encoding="utf-8", newline="\n") as changelog_file:
            changelog_file.write(text)


class RenderTests(ScratchRepository):
    def test_lists_every_commit_newest_first_with_short_hash(self):
        hashes = [self.commit(subject) for subject in ("First", "Second", "Third")]
        text = self.render()
        self.assertEqual(headings(text), ["Unreleased"])
        self.assertEqual(entries(text), [("Third", hashes[2][:7]), ("Second", hashes[1][:7]), ("First", hashes[0][:7])])

    def test_version_tags_open_sections_newest_first(self):
        self.commit("First")
        self.commit("Second")
        git(self.repository, "tag", "v0.1.0")
        self.commit("Third")
        git(self.repository, "tag", "-a", "v0.2.0", "-m", "annotated")
        self.commit("Fourth")
        git(self.repository, "tag", "not-a-version")
        text = self.render()
        self.assertEqual(headings(text), ["Unreleased", "v0.2.0", "v0.1.0"])
        self.assertEqual([line for line, _ in entries(text)], ["Fourth", "Third", "Second", "First"])

    def test_skip_trailer_drops_the_commit(self):
        self.commit("Kept")
        self.commit("Fix a typo\n\nChangelog: skip")
        self.commit("Also kept\n\nChangelog: SKIP")
        self.assertEqual([line for line, _ in entries(self.render())], ["Kept"])

    def test_text_trailer_replaces_the_subject(self):
        self.commit("Subject nobody should read\n\nBody.\n\nChangelog: The line readers see")
        self.assertEqual([line for line, _ in entries(self.render())], ["The line readers see"])

    def test_text_in_the_body_is_not_a_trailer(self):
        self.commit("Kept\n\nChangelog: skip appears here mid paragraph\nand the paragraph goes on.\n\nLast paragraph.")
        self.assertEqual([line for line, _ in entries(self.render())], ["Kept"])

    def test_only_first_parent_commits_are_listed(self):
        self.commit("Base")
        git(self.repository, "checkout", "-q", "-b", "side")
        self.commit("On the side branch")
        git(self.repository, "checkout", "-q", "main")
        self.commit("On main")
        git(self.repository, "merge", "-q", "--no-ff", "-m", "Merge the side branch", "side")
        self.assertEqual([line for line, _ in entries(self.render())], ["Merge the side branch", "On main", "Base"])


class CheckTests(ScratchRepository):
    def setUp(self):
        super().setUp()
        for subject in ("First", "Second", "Third"):
            self.commit(subject)

    def problems(self):
        return changelog.check(self.repository, self.changelog_path, "HEAD")

    def test_passes_on_head(self):
        self.write(self.render())
        self.assertEqual(self.problems(), [])

    def test_passes_on_heads_parent(self):
        self.write(self.render())
        self.commit("The commit that writes the changelog")
        self.assertEqual(self.problems(), [])

    def test_fails_when_behind_heads_parent(self):
        self.write(self.render())
        self.commit("Fourth")
        self.commit("Fifth")
        self.assertIn("missing: - Fourth (%s)" % git(self.repository, "rev-parse", "--short=7", "HEAD^").strip(), self.problems())

    def test_fails_when_a_line_is_missing(self):
        text = self.render()
        self.write("".join(line + "\n" for line in text.splitlines() if not line.startswith("- Second")))
        self.assertTrue(any(problem.startswith("missing: - Second") for problem in self.problems()))

    def test_fails_when_lines_are_misordered(self):
        lines = self.render().splitlines()
        third, second = lines.index(next(line for line in lines if line.startswith("- Third"))), lines.index(next(line for line in lines if line.startswith("- Second")))
        lines[third], lines[second] = lines[second], lines[third]
        self.write("".join(line + "\n" for line in lines))
        self.assertIn("every line is present, in another order", self.problems())

    def test_fails_when_the_file_is_absent(self):
        self.assertEqual(len(self.problems()), 1)

    def test_crlf_checkout_still_matches(self):
        with open(self.changelog_path, "w", encoding="utf-8", newline="\r\n") as changelog_file:
            changelog_file.write(self.render())
        self.assertEqual(self.problems(), [])

    def test_main_exit_codes(self):
        self.write(self.render())
        self.assertEqual(changelog.main(["--check", "--repository", self.repository]), 0)
        self.commit("Fourth")
        self.commit("Fifth")
        self.assertEqual(changelog.main(["--check", "--repository", self.repository]), 1)


class ReleaseTests(ScratchRepository):
    def test_release_commit_carries_a_changelog_that_matches_its_tag(self):
        self.commit("First")
        git(self.repository, "tag", "v0.1.0")
        self.commit("Second")
        self.commit("Third")
        self.write(self.render(release_name="v0.2.0"))
        git(self.repository, "add", changelog.CHANGELOG_NAME)
        self.commit("Release v0.2.0\n\nChangelog: skip")
        git(self.repository, "tag", "v0.2.0")
        self.assertEqual(changelog.check(self.repository, self.changelog_path, "v0.2.0"), [])
        notes = changelog.release_notes(self.repository, "v0.2.0")
        self.assertEqual([line for line, _ in entries(notes)], ["Third", "Second"])
        self.assertEqual([line for line, _ in entries(changelog.release_notes(self.repository, "v0.1.0"))], ["First"])

    def test_release_name_must_be_a_new_version(self):
        self.commit("First")
        git(self.repository, "tag", "v0.1.0")
        with self.assertRaises(changelog.ChangelogError):
            self.render(release_name="v0.1.0")
        with self.assertRaises(changelog.ChangelogError):
            self.render(release_name="next")


def expected_history(repository, revision="HEAD"):
    """(short hash, subject) of every first-parent commit without a skip trailer, newest first.

    Read through git interpret-trailers on each full message, not through the generator's own log format,
    so a mistake in how the generator reads trailers does not cancel out here.
    """
    hashes = git(repository, "rev-list", "--first-parent", revision).split()
    expected = []
    for commit_hash in hashes:
        message = git(repository, "show", "-s", "--format=%B", commit_hash)
        subject = message.splitlines()[0] if message.strip() else ""
        line = subject
        if "changelog:" in message.lower():
            parsed = subprocess.run(
                ["git", "interpret-trailers", "--parse"], input=message,
                check=True, capture_output=True, text=True, encoding="utf-8",
            ).stdout
            values = [entry.split(":", 1)[1].strip() for entry in parsed.splitlines() if entry.lower().startswith("changelog:")]
            if values:
                line = None if values[-1].lower() == "skip" else values[-1]
        if line is not None:
            expected.append((commit_hash[:7], line))
    return expected


class RealHistoryTests(unittest.TestCase):
    def test_every_commit_is_listed_once_in_order(self):
        text = changelog.render_revision(REPOSITORY, "HEAD")
        listed = [(short_hash, line) for line, short_hash in entries(text)]
        expected = expected_history(REPOSITORY)
        self.assertGreater(len(expected), 0)
        missing = [entry for entry in expected if entry not in listed]
        self.assertEqual(missing, [], "commits missing from the changelog")
        self.assertEqual(listed, expected, "changelog order differs from git rev-list --first-parent")


if __name__ == "__main__":
    unittest.main(verbosity=2)
