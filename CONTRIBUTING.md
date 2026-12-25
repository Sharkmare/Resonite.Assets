# Contributing

You may use AI tools, but you must review and understand every commit and pull request you submit. [AI_POLICY.md](AI_POLICY.md) sets out what that means.

## Reporting a file we handle wrong

A file this library fails to read, write, convert or check is the most useful report you can send. Open an issue with the **A file we handle wrong** form: it asks for the file, the format and language, the command or call you ran, its output, what Resonite or the program that made the file shows, and the versions. Zip the file first, since GitHub refuses asset extensions as they are, and link it instead when it is over 25 MB. Issues are public: share only files you have the right to share.

Without a file, use **Something went wrong** for a problem, **I wish it could do this** for something new you want to make or do in Resonite, and **Question, or not sure if it's a bug** for anything else. None of them needs programming knowledge: only a title and a short description are required.

## Changing a format

1. Find the behaviour in the engine source and name the engine type in a code comment. A fact about the format itself belongs on its [Resonite wiki](https://wiki.resonite.com/Default_file_formats) page; `docs/formats/` holds only engine details the wiki does not cover.
2. Change the .NET implementation. If no golden file covers the case, add one to `FixtureCatalog`.
3. Regenerate the fixtures and run the engine tests.
4. Update Python and Rust to match the new fixtures, then run the conformance driver.

```powershell
$env:RESONITE_ASSETS_WRITE_FIXTURES = "1"; dotnet test dotnet/tests/Resonite.Assets.Tests; Remove-Item Env:RESONITE_ASSETS_WRITE_FIXTURES
dotnet test dotnet/tests/Resonite.Assets.EngineTests
python conformance/run_conformance.py --build --keep
```

## Adding a format or a converter

1. Add the format, or the conversion, to `catalog/formats.json`. Status `planned` needs a `roadmap` entry naming a section of [ROADMAP.md](ROADMAP.md).
2. Run `python catalog/check_catalog.py --write-doc`. It fails when the engine imports the extension under another class than the entry says.
3. Implement it in .NET first, then Python and Rust, as for a changed format. A conversion follows the loss rules in [conformance/README.md](conformance/README.md).
4. Set the status to `implemented` once every language passes conformance. A conversion lists its `losses`, empty when it carries everything.

## Adding an import finding

A finding is an entry in `catalog/import_findings.json`, and every import check in the three languages reports it by the same id. Run `python catalog/check_catalog.py --write-doc` to regenerate [docs/known-asset-bugs.md](docs/known-asset-bugs.md). A package route of `avoids` names the engine test that proves it. A test in another repository also names that repository, which must be listed under `test_repositories`.

The check looks a cited test up in a checkout of its repository when it finds one: `--checkout Resonite.Objects=PATH`, then the environment variable `CHECKOUT_RESONITE_OBJECTS`, then a sibling folder named after the repository. It reads the checkout's `origin/HEAD`, because the public catalog cites only pushed tests, and reads the files on disk when the checkout is not a git repository. With no checkout found, it prints a notice and skips the lookup, as it does in this repository's CI.

## Adding a language

1. Implement the formats with the layers in [ARCHITECTURE.md](ARCHITECTURE.md).
2. Implement the command line in [conformance/README.md](conformance/README.md), including its exit codes.
3. Test against the files in `fixtures/`, and unit test your own helpers.
4. Benchmark the inputs in [docs/benchmarks.md](docs/benchmarks.md).
5. Add the language to `conformance/languages.json` and run the driver.

List anything your language cannot match, and why, in its README.

## Code style

- Keep the layers of [ARCHITECTURE.md](ARCHITECTURE.md): don't copy code within a language; if two formats need the same thing, move it into a lower layer.
- Keep all data by default. Anything that drops precision, bone influences, channels or other data needs an option that names it.
- Name things for what they hold or do, so the code explains itself. The default is no comment.
- Write no docstrings: nothing at the top of a file and nothing at the start of a function or class. Command line help goes in the argument parser.
- Add a comment only when it is necessary, for a reason or trap the code cannot show, such as the engine type a rule comes from, on one short line. In C#, use `///` only on a public member whose name and signature cannot carry the meaning.
- Do not wrap by hand: a comment, sentence, paragraph or list item is one line.
- When you change code, remove the docstrings and unnecessary comments of that code in the same change.
- Before you add a generic function, look for it in the repository. Use or extend what exists.
- After writing a test, break the code it covers and check that the test fails.

## Running all tests

```powershell
dotnet test dotnet/Resonite.Assets.slnx
python -m pytest python/tests conformance/tests
cargo test --offline --manifest-path rust/Cargo.toml
python conformance/run_conformance.py --build
```

`python checks/changed_tests.py` runs only the groups whose files changed. It needs nothing outside the repository: the runner is `checks/test_runner.py`, and `CHANGED_TESTS_RUNNER` names another copy of it to run instead.

## Changelog

[CHANGELOG.md](CHANGELOG.md) is written from the commit history by `python checks/changelog.py --write`, never by hand. Each commit on `main` is one line, its subject and short hash, under the newest version tag that contains it, or under Unreleased. So write the subject as the line a reader of the changelog should see: the feature, fix or change itself, at most 60 characters, without a full stop.

A subject starts with its type, `feat`, `fix`, `perf`, `refactor`, `docs`, `test`, `build`, `ci`, `chore` or `revert`, with an optional scope: `feat: Login`, `feat(fbx): Camera import`. It does not name the files edited or how the change was checked, and most commits have no body.

Authors do not touch CHANGELOG.md. Whoever merges into `main` regenerates it after the merge and commits it with the trailer `Changelog: skip`. The Changelog workflow fails on `main` when the file is missing any commit before HEAD.

A trailer at the end of the commit message changes a commit's line:

```text
Changelog: skip
```

leaves the commit out: merges, typo fixes, banner changes. Any other text replaces the subject:

```text
Changelog: Refuse empty files instead of crashing on them
```

A release is one commit and one tag. `python checks/changelog.py --write --release v0.2.0` heads the untagged commits `v0.2.0`; commit that with `Changelog: skip`, then tag the commit `v0.2.0`. The Release workflow checks the changelog at the tag and publishes that section as the GitHub release notes.

`python checks/tests/test_changelog.py` tests the generator, and `python checks/tests/sabotage_changelog.py` shows each test fails when the generator is broken.
