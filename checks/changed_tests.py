import importlib.util
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(HERE, ".."))
CONFIG = os.path.join(ROOT, "checks/test_groups.json")
STATE = os.path.join(ROOT, "checks/.test_state.json")
SHARED_RUNNER = os.path.join(os.environ.get("NEXULAN_CHECKS", "C:/Hive/Nexulan/deploy/checks"), "changed_tests.py")


def load_shared_runner():
    spec = importlib.util.spec_from_file_location("hive_changed_tests", SHARED_RUNNER)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


if __name__ == "__main__":
    sys.exit(load_shared_runner().main_for_project(ROOT, CONFIG, STATE))
