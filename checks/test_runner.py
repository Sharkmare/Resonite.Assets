import argparse
import fnmatch
import glob
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_ROOT = os.path.normpath(os.path.join(HERE, "..", ".."))
DEFAULT_CONFIG = os.path.join(HERE, "test_groups.json")
DEFAULT_STATE = os.path.join(HERE, ".test_state.json")
CHANGED_SAMPLE = 3
CONFIG_HELP = """\
Config, top level:
  groups           list of groups (below), required
  exclude          globs no group ever watches (generated output, caches)
  must_be_run      globs of test files each of which some group's run command must name, by path, file name, stem
                   (`cargo test --test NAME`) or dotted module (`-m unittest tests.test_x`)
  not_checks       {file name or relative path: reason} files matched by must_be_run that no group runs on purpose
  must_be_watched  globs of files each of which some group must watch
  strict_audit     true: every watch pattern must match a file, and every plain .py or .json argument of a run command
                   (no placeholder, not a flag) must exist from the group's cwd
  required_group_keys  extra keys every group must carry (a project that demands sabotage or expected_seconds)
  placeholders     {NAME: environment variable or null}: project placeholders usable as {NAME} in run and env values. A
                   value comes from --define NAME=VALUE, else the variable; a group that uses one with no value fails unrun.

Group: id, watch (globs from the root), run (argument lists), optional cwd, env, exclude, slow, expected_seconds (the stated
runtime, shown in the plan; a run over SLOW_FACTOR times it is flagged), sabotage (argument lists that must each exit
non-zero, run by --sabotage). {python} and {root} always expand.

The config is audited on every run and a problem exits 2 before anything runs. State holds each group's fingerprint from its
last pass and is written only after a pass, merged into the file under `<state>.lock`, so a failed group stays selected and
two runs at once keep each other's passes.
"""
REQUIRED_GROUP_KEYS = ("id", "watch", "run")
COMMAND_LIST_KEYS = ("run", "sabotage")
SNAPSHOT_IGNORE = ("reports", "__pycache__", "*.pyc", ".test_state.json", ".git")
SNAPSHOT_KEPT_PACKAGES = ("axe-core",)
SLOW_FACTOR = 3.0
STATE_LOCK_STALE_SECONDS = 60
STATE_LOCK_POLL_SECONDS = 0.1
PLACEHOLDER = re.compile(r"\{([A-Za-z_][A-Za-z0-9_]*)\}")
EXIT_FAILED = 1
EXIT_CONFIG_PROBLEM = 2


class ConfigError(Exception):
    pass


class MissingPlaceholder(Exception):
    pass


def load_config(path):
    with open(path, encoding="utf-8") as handle:
        config = json.load(handle)
    groups = config.get("groups")
    if not isinstance(groups, list) or not groups:
        raise ConfigError("config needs a non-empty groups list")
    seen = set()
    for group in groups:
        missing = [key for key in REQUIRED_GROUP_KEYS + tuple(config.get("required_group_keys", [])) if key not in group or group[key] in ("", [], None)]
        if missing:
            raise ConfigError("group %r is missing %s" % (group.get("id"), ", ".join(missing)))
        if group["id"] in seen:
            raise ConfigError("duplicate group id %s" % group["id"])
        seen.add(group["id"])
        for key in COMMAND_LIST_KEYS:
            if key in group and not (group[key] and all(isinstance(command, list) and command for command in group[key])):
                raise ConfigError("group %s: every %s entry must be a non-empty argument list" % (group["id"], key))
    return config


def load_state(path):
    try:
        with open(path, encoding="utf-8") as handle:
            return json.load(handle)
    except (OSError, ValueError):
        return {}


def save_state(path, state):
    folder = os.path.dirname(os.path.abspath(path))
    os.makedirs(folder, exist_ok=True)
    temporary = "%s.%d.tmp" % (path, os.getpid())
    with open(temporary, "w", encoding="utf-8", newline="") as handle:
        json.dump(state, handle, sort_keys=True, indent=1)
    os.replace(temporary, path)


def acquire_state_lock(path):
    """A lock older than STATE_LOCK_STALE_SECONDS was left by a dead run, so it is removed."""
    lock_path = path + ".lock"
    os.makedirs(os.path.dirname(os.path.abspath(lock_path)), exist_ok=True)
    while True:
        try:
            os.close(os.open(lock_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY))
            return lock_path
        except FileExistsError:
            try:
                if time.time() - os.path.getmtime(lock_path) > STATE_LOCK_STALE_SECONDS:
                    os.remove(lock_path)
                    continue
            except OSError:
                continue
            time.sleep(STATE_LOCK_POLL_SECONDS)


def record_pass(path, group_id, fingerprint_now):
    """Merges into the state file as it is on disk now, so a concurrent run's passes survive."""
    lock_path = acquire_state_lock(path)
    try:
        state = load_state(path)
        state[group_id] = fingerprint_now
        save_state(path, state)
    finally:
        os.remove(lock_path)


def make_snapshot(root, destination):
    if os.path.exists(destination):
        shutil.rmtree(destination)
    base_ignore = shutil.ignore_patterns(*SNAPSHOT_IGNORE)

    def ignore(directory, names):
        skipped = set(base_ignore(directory, names))
        if os.path.basename(directory) == "node_modules":
            skipped |= {name for name in names if name not in SNAPSHOT_KEPT_PACKAGES}
        return skipped

    shutil.copytree(root, destination, ignore=ignore)
    return destination


def file_digest(path):
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for block in iter(lambda: handle.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def matching_files(root, patterns, excluded=()):
    """Relative paths (forward slashes) of the files the globs match, minus the excluded ones."""
    found = set()
    for pattern in patterns:
        for relative in glob.glob(pattern, root_dir=root, recursive=True):
            relative = relative.replace("\\", "/")
            if os.path.isfile(os.path.join(root, relative)) and not any(fnmatch.fnmatch(relative, rule) for rule in excluded):
                found.add(relative)
    return sorted(found)


def fingerprint(root, group, global_excludes):
    excluded = list(global_excludes) + list(group.get("exclude", []))
    return {relative: file_digest(os.path.join(root, relative)) for relative in matching_files(root, group["watch"], excluded)}


def changed_files(before, now, root=None):
    names = set(before) | set(now)
    changed = []
    for name in names:
        if before.get(name) == now.get(name):
            continue
        no_longer_watched = name in before and name not in now and root is not None and os.path.exists(os.path.join(root, name))
        if not no_longer_watched:
            changed.append(name)
    return sorted(changed)


def names_file(argument, relative):
    """True for the file's path, name, stem or dotted module, with any `::node` or `.Case` suffix."""
    argument = argument.replace("\\", "/").split("::")[0]
    basename = relative.rsplit("/", 1)[-1]
    stem = basename.split(".")[0] if not basename.startswith(".") else basename
    without_suffix = relative.rsplit(".", 1)[0] if "." in basename else relative
    if argument in (relative, basename) or argument.endswith("/" + basename):
        return True
    module_parts = argument.split(".")
    for end in range(len(module_parts), 0, -1):
        module_path = "/".join(module_parts[:end])
        if module_path and (without_suffix == module_path or without_suffix.endswith("/" + module_path)) and module_parts[end - 1] == stem:
            return True
    return False


def run_arguments(group):
    return [argument for command in group["run"] for argument in command]


def is_not_check(relative, not_checks):
    return relative in not_checks or relative.rsplit("/", 1)[-1] in not_checks


def strict_problems(root, group, global_excludes):
    problems = []
    excluded = list(global_excludes) + list(group.get("exclude", []))
    for pattern in group["watch"]:
        if not matching_files(root, [pattern], excluded):
            problems.append("group %s: watch pattern %r matches no file" % (group["id"], pattern))
    working_directory = group.get("cwd", ".")
    for argument in run_arguments(group):
        names_a_file = argument.endswith((".py", ".json")) and "{" not in argument and not argument.startswith("-")
        if names_a_file and not os.path.exists(os.path.join(root, working_directory, argument)):
            problems.append("group %s: run names %s, which does not exist from %s" % (group["id"], argument, working_directory))
    return problems


def audit(root, config):
    """The config's own defects (unwatched groups or files, unrun tests, bad not_checks), empty when sound."""
    problems = []
    global_excludes = config.get("exclude", [])
    not_checks = config.get("not_checks", {})
    watched = set()
    for group in config["groups"]:
        files = fingerprint(root, group, global_excludes)
        if not files:
            problems.append("group %s watches no file" % group["id"])
        watched |= set(files)
        if config.get("strict_audit"):
            problems += strict_problems(root, group, global_excludes)
    must_run = matching_files(root, config.get("must_be_run", []), global_excludes)
    for relative in must_run:
        runners = [group["id"] for group in config["groups"] if any(names_file(argument, relative) for argument in run_arguments(group))]
        if is_not_check(relative, not_checks):
            problems += ["group %s runs %s, which is listed in not_checks" % (identifier, relative) for identifier in runners]
        elif not runners:
            problems.append("%s is not run by any group and not listed in not_checks" % relative)
    for name, reason in not_checks.items():
        if not reason:
            problems.append("not_checks entry %s needs a reason" % name)
        if not any(is_not_check(relative, {name: reason}) for relative in must_run):
            problems.append("not_checks entry %s names no file that must_be_run matches" % name)
    for relative in matching_files(root, config.get("must_be_watched", []), global_excludes):
        if relative not in watched:
            problems.append("%s is watched by no group" % relative)
    return problems


def plan(root, config, state, force_all=False, only=None):
    selected = []
    global_excludes = config.get("exclude", [])
    for group in config["groups"]:
        current = fingerprint(root, group, global_excludes)
        if only is not None and group["id"] not in only:
            selected.append((group, current, None))
            continue
        if force_all or only is not None:
            reason = ["requested"]
        elif group["id"] not in state:
            reason = ["never passed"]
        else:
            reason = changed_files(state[group["id"]], current, root)
        selected.append((group, current, reason or None))
    return selected


def placeholder_values(config, python, root, defines):
    """None marks a declared placeholder that has no value."""
    values = {"python": python, "root": root.replace("\\", "/")}
    for name, variable in config.get("placeholders", {}).items():
        values[name] = defines.get(name, os.environ.get(variable) if variable else None)
    values.update(defines)
    return values


def expand(argument, values):
    def substitute(match):
        name = match.group(1)
        if name not in values:
            return match.group(0)
        if values[name] is None:
            raise MissingPlaceholder(name)
        return values[name]
    return PLACEHOLDER.sub(substitute, argument)


def run_commands(group, key, root, values, stop_on_failure):
    """None when a placeholder the commands use has no value, so nothing ran."""
    try:
        environment = dict(os.environ, **{name: expand(value, values) for name, value in group.get("env", {}).items()})
        commands = [[expand(part, values) for part in command] for command in group[key]]
    except MissingPlaceholder as missing:
        print("      {%s} has no value: pass --define %s=VALUE or set its variable" % (missing, missing), flush=True)
        return None
    working_directory = os.path.join(root, group.get("cwd", "."))
    codes = []
    for argv in commands:
        print("      $ " + " ".join(argv), flush=True)
        codes.append(subprocess.run(argv, cwd=working_directory, env=environment).returncode)
        if stop_on_failure and codes[-1] != 0:
            break
    return codes


def run_group(group, root, values):
    codes = run_commands(group, "run", root, values, stop_on_failure=True)
    return codes is not None and all(code == 0 for code in codes)


def sabotage_group(group, root, values):
    """Each sabotage command checks something deliberately wrong, so every one of them must fail."""
    if not group.get("sabotage"):
        print("      no sabotage commands", flush=True)
        return False
    codes = run_commands(group, "sabotage", root, values, stop_on_failure=False)
    return codes is not None and all(code != 0 for code in codes)


def describe(reason):
    sample = ", ".join(reason[:CHANGED_SAMPLE])
    return sample + (" and %d more" % (len(reason) - CHANGED_SAMPLE) if len(reason) > CHANGED_SAMPLE else "")


def stated(group):
    return "~%4ss  " % group["expected_seconds"] if "expected_seconds" in group else ""


def parse_defines(pairs, parser):
    defines = {}
    for pair in pairs or []:
        name, separator, value = pair.partition("=")
        if not separator or not PLACEHOLDER.fullmatch("{%s}" % name):
            parser.error("--define takes NAME=VALUE, got %r" % pair)
        defines[name] = value
    return defines


def build_parser():
    parser = argparse.ArgumentParser(description="Run only the tests whose watched files changed since they last passed.",
                                     epilog=CONFIG_HELP, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--root", default=DEFAULT_ROOT)
    parser.add_argument("--config", default=DEFAULT_CONFIG)
    parser.add_argument("--state", default=DEFAULT_STATE)
    parser.add_argument("--all", action="store_true", help="run every group")
    parser.add_argument("--only", nargs="+", help="run just these group ids")
    parser.add_argument("--skip-slow", action="store_true", help="leave out groups marked slow")
    parser.add_argument("--list", action="store_true", help="show the plan and run nothing")
    parser.add_argument("--audit", action="store_true", help="check the config against the files on disk and run nothing")
    parser.add_argument("--sabotage", action="store_true", help="run the selected groups' sabotage commands; each must fail")
    parser.add_argument("--define", action="append", metavar="NAME=VALUE", help="value for a project placeholder {NAME}")
    parser.add_argument("--snapshot", nargs="?", const="", metavar="DIR", help="test a copy of the tree so edits made meanwhile cannot disturb the run; with DIR the copy is kept there (deploy from it), without DIR a temporary copy is used and removed")
    return parser


def main(argv=None):
    parser = build_parser()
    arguments = parser.parse_args(argv)
    defines = parse_defines(arguments.define, parser)
    try:
        config = load_config(arguments.config)
    except ConfigError as problem:
        print("config error: %s" % problem)
        return EXIT_CONFIG_PROBLEM
    problems = audit(arguments.root, config)
    for problem in problems:
        print("config error: " + problem)
    if arguments.audit:
        print("audit: %d problems in %d groups" % (len(problems), len(config["groups"])))
    if problems:
        return EXIT_CONFIG_PROBLEM
    if arguments.audit:
        return 0
    known = {group["id"] for group in config["groups"]}
    if arguments.only and set(arguments.only) - known:
        parser.error("unknown group: %s" % ", ".join(sorted(set(arguments.only) - known)))

    temporary_snapshot = None
    if arguments.snapshot is not None:
        destination = arguments.snapshot or tempfile.mkdtemp(prefix="changed_tests_snapshot_")
        temporary_snapshot = None if arguments.snapshot else destination
        arguments.root = make_snapshot(arguments.root, destination)
        print("testing a snapshot of the tree at %s" % arguments.root, flush=True)
    try:
        return run(arguments, config, defines)
    finally:
        if temporary_snapshot:
            shutil.rmtree(temporary_snapshot, ignore_errors=True)


def run(arguments, config, defines):
    state = load_state(arguments.state)
    only = set(arguments.only) if arguments.only else None
    entries = plan(arguments.root, config, state, arguments.all, only)
    if arguments.sabotage and only is None and not arguments.all:
        entries = [(group, current, ["sabotage"]) for group, current, _ in entries]

    to_run = [(group, current, reason) for group, current, reason in entries if reason and not (arguments.skip_slow and group.get("slow"))]
    for group, _, reason in entries:
        if not reason:
            print("skip  %-22s %sunchanged" % (group["id"], stated(group)))
        elif arguments.skip_slow and group.get("slow"):
            print("skip  %-22s %sslow, skipped on request" % (group["id"], stated(group)))
        else:
            print("run   %-22s %s%s" % (group["id"], stated(group), describe(reason)))
    if arguments.list or not to_run:
        print("%d of %d groups would run" % (len(to_run), len(entries)) if arguments.list else "nothing changed, nothing to run")
        return 0

    values = placeholder_values(config, sys.executable, arguments.root, defines)
    failed, outcomes = [], []
    for group, current, _ in to_run:
        print("\n== %s%s" % (group["id"], " (sabotage)" if arguments.sabotage else ""), flush=True)
        started = time.time()
        if arguments.sabotage:
            passed = sabotage_group(group, arguments.root, values)
        else:
            passed = run_group(group, arguments.root, values)
        outcomes.append((group, passed, time.time() - started))
        if passed and not arguments.sabotage:
            record_pass(arguments.state, group["id"], current)
        elif not passed:
            failed.append(group["id"])
    print("\nresult")
    for group, passed, seconds in outcomes:
        expected = group.get("expected_seconds")
        note = "" if expected is None else " (stated ~%ss)%s" % (expected, "  SLOW" if seconds > SLOW_FACTOR * expected else "")
        print("  %-5s %-22s %6.1fs%s" % ("ok" if passed else "FAIL", group["id"], seconds, note))
    print("%d groups ran, %d skipped, %d failed" % (len(outcomes), len(entries) - len(outcomes), len(failed)))
    return EXIT_FAILED if failed else 0


def main_for_project(root, config, state, argv=None, defines=()):
    """Defaults root, config and state for a project's changed_tests.py, and the caller's --define wins."""
    arguments = list(sys.argv[1:] if argv is None else argv)
    for flag, value in (("--root", root), ("--config", config), ("--state", state)):
        if flag not in arguments:
            arguments += [flag, str(value)]
    return main([part for define in defines for part in ("--define", define)] + arguments)


if __name__ == "__main__":
    sys.exit(main())
