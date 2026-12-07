from __future__ import annotations

NOT_BUILT = ("Upgrade 3 (memory) is not built yet. guide/upgrade-3-memory.md says how; "
             "DESK_BUILD=reference runs the finished one.")


def facts_to_keep(text: str) -> list[str]:
    raise NotImplementedError(NOT_BUILT)


def wants_forgetting(text: str) -> bool:
    raise NotImplementedError(NOT_BUILT)


def expires_at(now: int) -> int:
    raise NotImplementedError(NOT_BUILT)


def memory_note(remembered: list[tuple[str, str]]) -> str:
    raise NotImplementedError(NOT_BUILT)
