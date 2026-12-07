import sys
from pathlib import Path

FOLDER = str(Path(__file__).resolve().parents[2] / "section-01-checks-in-code" / "python")
if FOLDER not in sys.path:
    sys.path.append(FOLDER)
