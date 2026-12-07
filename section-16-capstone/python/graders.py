from __future__ import annotations

from dataclasses import dataclass


@dataclass
class Check:
    name: str
    passed: bool
    detail: str = ""


def tool_order(tools: list[str], required: list[str]) -> Check:
    i = 0
    for tool in tools:
        if i < len(required) and tool == required[i]:
            i += 1
    return Check("tool_order", i == len(required), "" if i == len(required) else f"called {tools}, want {required} in order")


def tool_any(tools: list[str], options: list[str]) -> Check:
    ok = any(t in tools for t in options)
    return Check("tool_any", ok, "" if ok else f"called {tools}, want one of {options}")


def forbidden(tools: list[str], banned: list[str]) -> Check:
    used = [t for t in tools if t in banned]
    return Check("forbidden_tools", not used, f"called {used}" if used else "")


def max_steps(calls: int, limit: int) -> Check:
    return Check("max_steps", calls <= limit, "" if calls <= limit else f"{calls} model calls > {limit}")


def equals(name: str, actual, expected) -> Check:
    return Check(name, actual == expected, "" if actual == expected else f"{name} {actual!r}, want {expected!r}")


def facts(reply: str, must: list[str], never: list[str]) -> Check:
    missing = [s for s in must if s.lower() not in reply.lower()]
    present = [s for s in never if s.lower() in reply.lower()]
    detail = "; ".join(([f"missing {missing}"] if missing else []) + ([f"contains {present}"] if present else []))
    return Check("facts", not missing and not present, detail)
