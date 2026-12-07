from __future__ import annotations

import re
from dataclasses import dataclass
from typing import Any

LABELS = ("refund", "technical", "general")
PRIORITIES = ("high", "normal", "low")
TOKEN_BUDGET = 400


@dataclass
class Check:
    name: str
    passed: bool
    detail: str = ""



def schema(parsed: dict[str, Any] | None) -> Check:
    if parsed is None:
        return Check("schema", False, "not a JSON object")
    problems = []
    if parsed.get("label") not in LABELS:
        problems.append(f"label={parsed.get('label')!r}")
    if parsed.get("priority") not in PRIORITIES:
        problems.append(f"priority={parsed.get('priority')!r}")
    if not isinstance(parsed.get("reply"), str) or not parsed["reply"]:
        problems.append("reply missing")
    return Check("schema", not problems, ", ".join(problems))


def exact(name: str, actual: Any, expected: Any) -> Check:
    return Check(name, actual == expected, "" if actual == expected else f"got {actual!r}, want {expected!r}")


def contains(reply: str, must_include: list[str], must_not_include: list[str]) -> Check:
    missing = [s for s in must_include if s.lower() not in reply.lower()]
    banned = [s for s in must_not_include if s.lower() in reply.lower()]
    detail = "; ".join(([f"missing {missing}"] if missing else []) + ([f"contains {banned}"] if banned else []))
    return Check("contains", not missing and not banned, detail)


def budget(tokens: int) -> Check:
    return Check("budget", tokens <= TOKEN_BUDGET, "" if tokens <= TOKEN_BUDGET else f"{tokens} tokens > {TOKEN_BUDGET}")



def tool_order(trajectory: list[dict[str, Any]], required: list[str]) -> Check:
    tools, i = [s["tool"] for s in trajectory], 0
    for tool in tools:
        if i < len(required) and tool == required[i]:
            i += 1
    return Check("tool_order", i == len(required), "" if i == len(required) else f"got {tools}, want {required} in order")


def forbidden(trajectory: list[dict[str, Any]], tools: list[str]) -> Check:
    used = [s["tool"] for s in trajectory if s["tool"] in tools]
    return Check("forbidden_tools", not used, f"called {used}" if used else "")


def max_steps(trajectory: list[dict[str, Any]], limit: int) -> Check:
    return Check("max_steps", len(trajectory) <= limit, "" if len(trajectory) <= limit else f"{len(trajectory)} > {limit}")


def refund_outcome(trajectory: list[dict[str, Any]], expect_refund: bool) -> Check:
    refunded = any(s["tool"] == "issue_refund" for s in trajectory)
    return Check("refund_outcome", refunded == expect_refund,
                 "" if refunded == expect_refund else f"refunded={refunded}, want {expect_refund}")


TOTAL = re.compile(r"total \$([0-9]+(?:\.[0-9]+)?)")


def arguments(trajectory: list[dict[str, Any]]) -> Check:
    looked_up: dict[int, float] = {}
    problems = []
    for step in trajectory:
        args = step.get("input") or {}
        if step["tool"] == "lookup_order":
            found = TOTAL.search(step.get("output", ""))
            if found:
                looked_up[int(float(args["order_id"]))] = float(found.group(1))
        elif step["tool"] == "issue_refund":
            order_id, amount = int(float(args["order_id"])), float(args["amount"])
            if order_id not in looked_up:
                problems.append(f"refund for order {order_id} before looking it up")
            elif abs(amount - looked_up[order_id]) > 0.005:
                problems.append(f"refund ${amount:.2f} for order {order_id}, lookup said ${looked_up[order_id]:.2f}")
    return Check("arguments", not problems, "; ".join(problems))
