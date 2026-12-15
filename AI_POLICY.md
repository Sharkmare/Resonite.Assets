# AI policy

You may use AI tools to write code, tests, documentation, commit messages and pull requests for this repository. You remain the author of everything you submit, and the same standards apply whoever or whatever typed it.

## What you must do

- **Review every line before you commit it.** Read the diff yourself. Do not commit code you have not read.
- **Understand what you submit.** You should be able to explain why each change is there, what it does, and what in the engine it follows. If a reviewer asks and you cannot answer, the change is not ready.
- **Check the claims against the source.** Format behaviour comes from the engine (see [ARCHITECTURE.md](ARCHITECTURE.md#sources)), not from what a tool says the engine does. A tool's description of a format, an API or a test result is a guess until you have confirmed it.
- **Run the tests yourself.** Report what you ran and what it printed. Do not describe tests as passing unless you saw them pass, and break the code a new test covers to check that the test can fail.
- **Write your own pull request description.** It should say what changed, why, and how you checked it, in your words. Keep it short and accurate rather than long and generated.

## What is not accepted

- Pull requests that the submitter cannot explain or defend in review.
- Changes made in bulk across files without a reason the submitter can state for each one.
- Invented engine behaviour, references, test output or benchmark numbers.
- Code whose license you do not know. Generated code that reproduces another project's code must follow that project's license and be listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Review

Reviewers may ask a contributor to walk through a change and may close a pull request that its author does not understand. Repeated submissions of unreviewed generated changes can lead to further pull requests from that contributor being declined.
