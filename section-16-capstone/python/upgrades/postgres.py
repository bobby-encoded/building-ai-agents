from __future__ import annotations

NOT_BUILT = ("Upgrade 5 (PostgreSQL) is not built yet. guide/upgrade-5-compose.md says how; "
             "DESK_BUILD=reference runs the finished one.")


def schema() -> str:
    raise NotImplementedError(NOT_BUILT)


def placeholders(sql: str) -> str:
    raise NotImplementedError(NOT_BUILT)


def lock_sql() -> str:
    raise NotImplementedError(NOT_BUILT)
