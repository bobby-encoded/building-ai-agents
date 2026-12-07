import sys
from pathlib import Path

_KIT = str(Path(__file__).resolve().parents[2] / "kit" / "python")
if _KIT not in sys.path:
    sys.path.insert(0, _KIT)
