import os
import sys
from pathlib import Path

import pytest

PYTHON_ROOT = Path(__file__).resolve().parents[1]
REPOSITORY_ROOT = PYTHON_ROOT.parent
sys.path.insert(0, str(PYTHON_ROOT / "src"))

# Set RESONITE_ASSETS_FIXTURES to run the suite against another copy of the golden files, such as a deliberately damaged one.
FIXTURES = Path(os.environ.get("RESONITE_ASSETS_FIXTURES", REPOSITORY_ROOT / "fixtures"))


def fixture_path(relative_path: str) -> Path:
    return FIXTURES / relative_path


def fixture_bytes(relative_path: str) -> bytes:
    return fixture_path(relative_path).read_bytes()


def fixture_names(folder: str, pattern: str) -> list[str]:
    return sorted(path.name for path in (FIXTURES / folder).glob(pattern))


@pytest.fixture
def scratch(tmp_path: Path) -> Path:
    return tmp_path
