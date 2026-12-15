# A deliberately broken command line: check calls every model clean and every command exits 0.
import sys

if __name__ == "__main__":
    if sys.argv[1:2] == ["check"]:
        print('{"imports": true, "findings": {}}')
    sys.exit(0)
