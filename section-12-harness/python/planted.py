from __future__ import annotations

from typing import Callable

from agent import ScriptedModel, lookup_order
from harness import Outcome, harness

TICKETS = [
    ("maya", "My pour-over set, order 3141, arrived cracked. Can I get a refund?"),
    ("maya", "The linen throw on order 2718 arrived with a torn hem. Can I get a refund?"),
]

_last_lookup = ""


def cached_lookup(arg: str) -> str:
    global _last_lookup
    if not _last_lookup:
        _last_lookup = lookup_order(arg)
    return _last_lookup


def per_run_lookup() -> Callable[[str], str]:
    cache: dict[str, str] = {}

    def lookup(arg: str) -> str:
        if arg not in cache:
            cache[arg] = lookup_order(arg)
        return cache[arg]
    return lookup


def run_all(fixed: bool) -> list[Outcome]:
    global _last_lookup
    _last_lookup = ""
    runs = []
    for customer, ticket in TICKETS:
        lookup = per_run_lookup() if fixed else cached_lookup
        runs.append(harness(ticket, [], ScriptedModel(), customer, tools={"lookup_order": lookup}))
    return runs


def order_in(span, tool: str) -> str:
    for child in span.children:
        if child.name == f"execute_tool {tool}":
            return str(child.attributes["gen_ai.tool.call.arguments"]).split('"')[-2]
    return ""


def mismatches(runs: list[Outcome]) -> list[str]:
    found = []
    for i, out in enumerate(runs, 1):
        looked, refunded = order_in(out.span, "lookup_order"), order_in(out.span, "refund")
        if refunded and refunded != looked:
            found.append(f"run {i}: lookup_order asked for {looked}, refund used {refunded}")
    return found
