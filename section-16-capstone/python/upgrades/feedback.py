from __future__ import annotations

NOT_BUILT = ("Upgrade 3 (the feedback loop) is not built yet. guide/upgrade-3-memory.md says how; "
             "DESK_BUILD=reference runs the finished one.")


def promote(checks: list[dict], cases: list[dict]) -> tuple[list[dict], list[dict]]:
    raise NotImplementedError(NOT_BUILT)
