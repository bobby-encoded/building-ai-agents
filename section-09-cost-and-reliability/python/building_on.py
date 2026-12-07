import sys
from pathlib import Path

_SECTION_3 = str(Path(__file__).resolve().parents[2] / "section-03-rag" / "python")
if _SECTION_3 not in sys.path:
    sys.path.append(_SECTION_3)
