from __future__ import annotations

NOT_BUILT = ("Upgrade 4 (the specialist) is not built yet. guide/upgrade-4-mcp.md says how; "
             "DESK_BUILD=reference runs the finished one.")


def pick(conversation: list[str]) -> str:
    raise NotImplementedError(NOT_BUILT)


def tools_for(agent: str, tools: list[str]) -> list[str]:
    raise NotImplementedError(NOT_BUILT)


def prompt_for(agent: str, base: str) -> str:
    raise NotImplementedError(NOT_BUILT)
