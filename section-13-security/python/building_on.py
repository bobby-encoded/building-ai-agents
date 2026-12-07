from __future__ import annotations

import importlib
import sys
from pathlib import Path
from types import ModuleType

ROOT = Path(__file__).resolve().parents[2]


def _course_modules() -> dict[str, ModuleType]:
    return {name: m for name, m in sys.modules.items()
            if name != "__main__" and str(getattr(m, "__file__", "") or "").startswith(str(ROOT))}


def borrow(section: str, name: str) -> ModuleType:
    folder = str(ROOT / section / "python")
    here = str(Path(__file__).resolve().parent)
    saved_path, ours = sys.path[:], _course_modules()
    for key in ours:
        del sys.modules[key]
    sys.path[:] = [folder, *(p for p in saved_path if p not in (here, ""))]
    try:
        return importlib.import_module(name)
    finally:
        sys.path[:] = saved_path
        for key in _course_modules():
            del sys.modules[key]
        sys.modules.update(ours)
