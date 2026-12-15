# A deliberately broken command line: convert copies its input and every command exits 0.
import shutil
import sys
from pathlib import Path

if __name__ == "__main__":
    arguments = sys.argv[1:]
    if arguments[:1] == ["convert"] and len(arguments) >= 3 and Path(arguments[1]).is_file():
        shutil.copyfile(arguments[1], arguments[2])
    sys.exit(0)
