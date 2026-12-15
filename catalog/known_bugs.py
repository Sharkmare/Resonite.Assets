import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
FINDINGS = ROOT / "catalog" / "import_findings.json"
KNOWN_BUGS_DOC = ROOT / "docs" / "known-asset-bugs.md"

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
REQUIRED = ("id", "formats", "effect", "kind", "counted_in", "summary", "responsible", "engine", "proof", "workaround")


def finding_problems(findings):
    problems, seen = [], set()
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
    return problems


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
    return "\n".join(lines) + "\n"


def render_known_bugs(findings):
    sections = [
        "# Known asset bugs",
        "",
        "Every way a file is known to fail or change on its way into Resonite, who is responsible for it, and the upstream "
        "issue that tracks it. A loss that follows only from an import setting the user chose is not listed. This page is generated from `catalog/import_findings.json` by `catalog/check_catalog.py "
        "--write-doc`: edit the catalog, never this page. The import checks in all three languages report these findings by "
        "id, and a client whose mods fix one can pass its id as a fixed finding. The last two sections are what the check "
        "also reports about the file itself, and what it reports when the caller says what the file must hold.",
        "",
    ]
    for kind, heading in (("defect", "Defects"), ("exporter-output", "Exporter output"), ("by-design", "Import rules"),
                          ("file", "File problems"), ("expectation", "Requested checks")):
        chosen = [finding for finding in findings["findings"] if finding["kind"] == kind]
        if chosen:
            sections += [f"## {heading}", "", findings["kinds"][kind], ""]
            sections += [render_finding(finding, findings) for finding in chosen]
    return "\n".join(sections).rstrip("\n") + "\n"
