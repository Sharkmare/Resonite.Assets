import importlib.util
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(HERE, ".."))
CONFIG = os.path.join(ROOT, "checks/test_groups.json")
STATE = os.path.join(ROOT, "checks/.test_state.json")
RUNNER_VARIABLE = "CHANGED_TESTS_RUNNER"


def runner_path():
    return os.environ.get(RUNNER_VARIABLE) or os.path.join(HERE, "test_runner.py")


def load_runner():
    spec = importlib.util.spec_from_file_location("test_runner", runner_path())
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


if __name__ == "__main__":
    sys.exit(load_runner().main_for_project(ROOT, CONFIG, STATE))
