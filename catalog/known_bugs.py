import os
import re
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
FINDINGS = ROOT / "catalog" / "import_findings.json"
KNOWN_BUGS_DOC = ROOT / "docs" / "known-asset-bugs.md"
ENGINE_TESTS = ROOT / "dotnet" / "tests" / "Resonite.Assets.EngineTests"
ENGINE_TEST_PATTERN = re.compile(r"public void (\w+)\(")
# A test in another repository is held to the shape of a C# method here, and looked up only when a checkout is found.
TEST_NAME_PATTERN = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")

PROOFS = {
    "assimp-oracle": "Imported through the Assimp Resonite ships, with the importer's flags",
    "engine-oracle": "Imported through Resonite's Assimp and the engine's own MeshX code",
    "decompile": "Read in the decompiled engine",
    "live": "Imported in a running Resonite client",
}
ISSUE_STATES = {"open", "closed"}
# Findings about the file itself, or about what the caller expects of it, have no upstream to report to.
UNOWNED_KINDS = {"file", "expectation"}
ID_PATTERN = re.compile(r"^[a-z0-9]+(-[a-z0-9]+)*$")
DATE_PATTERN = re.compile(r"^\d{4}-\d{2}-\d{2}$")
REQUIRED = ("id", "formats", "effect", "kind", "counted_in", "summary", "responsible", "engine", "proof", "workaround", "package")
# A route that claims a package avoids the finding today is proved by an engine test that loads what the package holds.
PROVED_ROUTES = {"avoids"}
PUSHED_REF = "origin/HEAD"


def engine_test_names(folder=ENGINE_TESTS):
    return {name for path in folder.glob("*.cs") for name in ENGINE_TEST_PATTERN.findall(path.read_text(encoding="utf-8"))}


def finding_problems(findings, engine_tests=None):
    problems, seen = [], set()
    engine_tests = engine_test_names() if engine_tests is None else engine_tests
    trackers, effects, kinds = findings["trackers"], findings["effects"], findings["kinds"]
    for finding in findings["findings"]:
        name = finding.get("id", "?")
        problems += [f"{name}: missing {key}" for key in REQUIRED if key not in finding]
        if not ID_PATTERN.match(name):
            problems.append(f"{name}: id is not kebab-case")
        if name in seen:
            problems.append(f"{name}: id appears twice")
        seen.add(name)
        if finding.get("effect") not in effects:
            problems.append(f"{name}: effect {finding.get('effect')!r} is not one of {sorted(effects)}")
        if finding.get("kind") not in kinds:
            problems.append(f"{name}: kind {finding.get('kind')!r} is not one of {sorted(kinds)}")
        if finding.get("proof") not in PROOFS:
            problems.append(f"{name}: proof {finding.get('proof')!r} is not one of {sorted(PROOFS)}")
        if not finding.get("responsible") and finding.get("kind") not in UNOWNED_KINDS:
            problems.append(f"{name}: names nobody responsible")
        for party in finding.get("responsible", []):
            problems += party_problems(name, party, trackers)
        fixed_by = finding.get("fixed_by")
        if fixed_by is not None and not (isinstance(fixed_by.get("mod"), str) and isinstance(fixed_by.get("setting"), str)):
            problems.append(f"{name}: fixed_by needs a mod and a setting")
        if "package" in finding:
            problems += package_problems(name, finding["package"], findings["package_routes"], engine_tests,
                                         findings.get("test_repositories", {}))
    return problems


def package_problems(name, package, routes, engine_tests, test_repositories):
    problems = []
    if package.get("route") not in routes:
        problems.append(f"{name}: package route {package.get('route')!r} is not one of {sorted(routes)}")
    if package.get("proof") not in PROOFS:
        problems.append(f"{name}: package proof {package.get('proof')!r} is not one of {sorted(PROOFS)}")
    if not package.get("how"):
        problems.append(f"{name}: package route says nothing of how")
    test = package.get("test")
    if package.get("route") in PROVED_ROUTES and (package.get("proof") != "engine-oracle" or not test):
        problems.append(f"{name}: package route {package.get('route')!r} needs an engine-oracle test")
    repository = package.get("repository")
    if repository is not None:
        if repository not in test_repositories:
            problems.append(f"{name}: package repository {repository!r} is not one of {sorted(test_repositories)}")
        if not test:
            problems.append(f"{name}: package repository {repository!r} names no test")
        elif not TEST_NAME_PATTERN.match(test):
            problems.append(f"{name}: package test {test!r} is not a test name")
    elif test and test not in engine_tests:
        problems.append(f"{name}: package test {test!r} is not an engine test")
    return problems


# A cross-repository test is looked up in a checkout of that repository when one is found, and skipped with a notice
# when not: public CI cannot see the other repository. The checkout comes from --checkout NAME=PATH, then the
# environment variable checkout_variable(NAME), then a sibling folder of this repository named NAME.
def checkout_variable(repository):
    return "CHECKOUT_" + re.sub(r"[^A-Za-z0-9]", "_", repository).upper()


def find_checkout(repository, given=None, environment=None, sibling_root=ROOT.parent):
    environment = os.environ if environment is None else environment
    if given is not None:
        return Path(given)
    if environment.get(checkout_variable(repository)):
        return Path(environment[checkout_variable(repository)])
    sibling = sibling_root / repository
    return sibling if sibling.is_dir() else None


# The names at the checkout's origin/HEAD when it has one, since a public catalog cites only pushed tests; otherwise the
# files on disk.
def checkout_test_names(checkout):
    checkout = Path(checkout)
    if (checkout / ".git").exists():
        listing = subprocess.run(["git", "-C", str(checkout), "grep", "-h", "-E", r"public void \w+\(", PUSHED_REF, "--", "*.cs"],
                                 capture_output=True, text=True, encoding="utf-8", check=False)
        if listing.returncode in (0, 1):
            return set(ENGINE_TEST_PATTERN.findall(listing.stdout)), PUSHED_REF
    files = (path for path in checkout.rglob("*.cs") if not {"bin", "obj"} & set(path.relative_to(checkout).parts))
    return {name for path in files for name in ENGINE_TEST_PATTERN.findall(path.read_text(encoding="utf-8"))}, "working tree"


def cross_repository_problems(findings, checkouts):
    problems, notices = [], []
    cited = {}
    for finding in findings["findings"]:
        package = finding.get("package", {})
        if package.get("repository") and package.get("test"):
            cited.setdefault(package["repository"], []).append((finding["id"], package["test"]))
    for repository, tests in sorted(cited.items()):
        checkout = checkouts.get(repository)
        if checkout is None:
            notices.append(f"{repository}: no checkout found, {len(tests)} test names not looked up "
                           f"(--checkout {repository}=PATH or {checkout_variable(repository)})")
            continue
        names, source = checkout_test_names(checkout)
        missing = [(finding_id, test) for finding_id, test in tests if test not in names]
        problems += [f"{finding_id}: package test {test!r} is not in {repository} at {checkout} ({source})" for finding_id, test in missing]
        notices.append(f"{repository}: {len(tests) - len(missing)} of {len(tests)} test names found in {checkout} ({source})")
    return problems, notices


def party_problems(name, party, trackers):
    tracker = trackers.get(party.get("party"))
    if tracker is None:
        return [f"{name}: responsible party {party.get('party')!r} has no tracker"]
    problems = []
    for issue in party.get("issues", []):
        if not issue.get("url", "").startswith(tracker["issues"] + "/"):
            problems.append(f"{name}: issue {issue.get('url')!r} is not on {tracker['issues']}")
        if issue.get("state") not in ISSUE_STATES:
            problems.append(f"{name}: issue {issue.get('url')!r} has state {issue.get('state')!r}")
        if not DATE_PATTERN.match(issue.get("checked", "")):
            problems.append(f"{name}: issue {issue.get('url')!r} has no checked date")
    return problems


def issue_text(party, tracker):
    if not party.get("issues"):
        return f"No issue filed yet. [File one]({tracker['new_issue']}) on the [{tracker['name']} tracker]({tracker['issues']})."
    return "; ".join(
        f"[{issue_label(issue['url'])}]({issue['url']}) ({issue['state']} when checked on {issue['checked']})" for issue in party["issues"])


def issue_label(url):
    repository, _, number = url.split("/")[-3:]
    return f"{repository}#{number}"


def render_finding(finding, findings):
    trackers = findings["trackers"]
    lines = [f"### `{finding['id']}`", "", finding["summary"], "",
             f"- Effect: {finding['effect']}. {findings['effects'][finding['effect']]}",
             f"- Formats: {', '.join(finding['formats'])}. Counted in {finding['counted_in']}."]
    if "setting" in finding:
        lines.append(f"- Reported when: {finding['setting'].replace('_', ' ')}.")
    for party in finding["responsible"]:
        tracker = trackers[party["party"]]
        lines.append(f"- Responsible: {tracker['name']}. {party['role']}")
        if finding["kind"] == "defect" or party.get("issues"):
            lines.append(f"- Upstream: {issue_text(party, tracker)}")
    if finding["engine"]:
        lines.append(f"- Engine source: {'; '.join(f'`{source}`' for source in finding['engine'])}.")
    lines.append(f"- Proof: {PROOFS[finding['proof']]}.")
    if "fixed_by" in finding:
        lines.append(f"- Fixed by the mod {finding['fixed_by']['mod']} (setting `{finding['fixed_by']['setting']}`): "
                     f"pass `{finding['id']}` as a fixed finding to stop reporting it.")
    lines.append(f"- Workaround: {finding['workaround']}")
    lines.append(package_line(finding["package"], findings["package_routes"], findings.get("test_repositories", {})))
    return "\n".join(lines) + "\n"


def package_line(package, routes, test_repositories):
    proof = f"engine test `{package['test']}`" if package.get("test") else PROOFS[package["proof"]].lower()
    repository = package.get("repository")
    if repository:
        proof += f" in [{repository}]({test_repositories[repository]['url']})"
    sources = f" ({'; '.join(f'`{source}`' for source in package['engine'])})" if package["engine"] else ""
    return f"- As a package ({package['route']}): {package['how']} {routes[package['route']]} Proof: {proof}{sources}."


def render_known_bugs(findings):
    sections = [
        "# Known asset bugs",
        "",
        "Every way a file is known to fail or change on its way into Resonite, who is responsible for it, and the upstream "
        "issue that tracks it. A loss that follows only from an import setting the user chose is not listed. This page is generated from `catalog/import_findings.json` by `catalog/check_catalog.py "
        "--write-doc`: edit the catalog, never this page. The import checks in all three languages report these findings by "
        "id, and a client whose mods fix one can pass its id as a fixed finding. The last two sections are what the check "
        "also reports about the file itself, and what it reports when the caller says what the file must hold. Each finding "
        "also says what happens on the package route: a `.resonitepackage` or record whose mesh is a MeshX and whose "
        "materials are components, which the engine loads without Assimp or the model importer.",
        "",
    ]
    for kind, heading in (("defect", "Defects"), ("exporter-output", "Exporter output"), ("by-design", "Import rules"),
                          ("file", "File problems"), ("expectation", "Requested checks")):
        chosen = [finding for finding in findings["findings"] if finding["kind"] == kind]
        if chosen:
            sections += [f"## {heading}", "", findings["kinds"][kind], ""]
            sections += [render_finding(finding, findings) for finding in chosen]
    return "\n".join(sections).rstrip("\n") + "\n"
