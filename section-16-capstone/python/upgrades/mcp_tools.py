from __future__ import annotations

NOT_BUILT = ("Upgrade 4 (MCP) is not built yet. guide/upgrade-4-mcp.md says how; "
             "DESK_BUILD=reference runs the finished one.")


def annotations(tool: str) -> dict:
    raise NotImplementedError(NOT_BUILT)


def call(desk, session: dict, token: str, tool: str, args: dict, now: int) -> tuple[str, bool]:
    raise NotImplementedError(NOT_BUILT)
