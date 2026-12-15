# Contributing

## Changing a format

1. Find the behaviour in the engine source. Name the engine type in a code comment and on the format's page in `docs/formats/`.
2. Change the .NET implementation. If no golden file covers the case, add one to `FixtureCatalog`.
3. Regenerate the fixtures and run the engine tests.
4. Update Python and Rust to match the new fixtures, then run the conformance driver.

```powershell
$env:RESONITE_ASSETS_WRITE_FIXTURES = "1"; dotnet test dotnet/tests/Resonite.Assets.Tests; Remove-Item Env:RESONITE_ASSETS_WRITE_FIXTURES
dotnet test dotnet/tests/Resonite.Assets.EngineTests
python conformance/run_conformance.py --build --keep
```

## Adding a language

1. Implement the formats with the layers in [ARCHITECTURE.md](ARCHITECTURE.md).
2. Implement the command line in [conformance/README.md](conformance/README.md), including its exit codes.
3. Test against the files in `fixtures/`, and unit test your own helpers.
4. Benchmark the inputs in [docs/benchmarks.md](docs/benchmarks.md).
5. Add the language to `conformance/languages.json` and run the driver.

List anything your language cannot match, and why, in its README.

## Code style

- Don't copy code within a language. If two formats need the same thing, move it into a lower layer.
- Keep all data by default. Anything that drops precision, bone influences, channels or other data needs an option that names it.
- Name things for what they hold or do. Use comments for reasons, constraints and the engine type a rule comes from, not to repeat the code.
- After writing a test, break the code it covers and check that the test fails.

## Running all tests

```powershell
dotnet test dotnet/Resonite.Assets.slnx
python -m pytest python/tests conformance/tests
cargo test --offline --manifest-path rust/Cargo.toml
python conformance/run_conformance.py --build
```

`python checks/changed_tests.py` runs only the groups whose files changed.
