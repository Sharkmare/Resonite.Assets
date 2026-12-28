import io
import os
import sys
from pathlib import Path

import pytest

PYTHON_ROOT = Path(__file__).resolve().parents[1]
REPOSITORY_ROOT = PYTHON_ROOT.parent
sys.path.insert(0, str(PYTHON_ROOT / "src"))

from resonite_assets import cli

# RESONITE_ASSETS_FIXTURES points the suite at another copy of the golden files.
FIXTURES = Path(os.environ.get("RESONITE_ASSETS_FIXTURES", REPOSITORY_ROOT / "fixtures"))


def fixture_path(relative_path: str) -> Path:
    return FIXTURES / relative_path


def fixture_bytes(relative_path: str) -> bytes:
    return fixture_path(relative_path).read_bytes()


def fixture_names(folder: str, pattern: str) -> list[str]:
    return sorted(path.name for path in (FIXTURES / folder).glob(pattern))


def run_cli(*args) -> tuple[int, str, str]:
    output, errors = io.StringIO(), io.StringIO()
    code = cli.run([str(arg) for arg in args], output, errors)
    return code, output.getvalue(), errors.getvalue()


@pytest.fixture
def scratch(tmp_path: Path) -> Path:
    return tmp_path
