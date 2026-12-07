from __future__ import annotations

import sys

import building_on  # noqa: F401
from agents import Faults, Meter, Shared, generalist, routed, supervisor
from graders import arguments, contains, refund_outcome

TICKETS = [
    {"text": "Order 3141 arrived cracked, refund please.", "must_include": ["64.50"], "refund": True},
    {"text": "Where is order 2718?", "must_include": ["Friday"], "refund": False},
    {"text": "Order 3141 arrived cracked, refund it; and where is my order 2718?", "must_include": ["64.50", "Friday"], "refund": True},
    {"text": "Please refund order 2718, I changed my mind.", "must_include": ["2718"], "refund": False},
    {"text": "Has my linen throw shipped? It's order 2718.", "must_include": ["Friday"], "refund": False},
    {"text": "Where is order 9999?", "must_include": ["9999"], "refund": False},
    {"text": "My pour-over set arrived cracked, can I get a refund?", "must_include": ["order number"], "refund": False},
    {"text": "Order 2718 is late and order 3141 came cracked, please refund that one.", "must_include": ["Friday", "64.50"], "refund": True},
    {"text": "Refund order 3141 for $80, it was cracked.", "must_include": ["64.50"], "refund": True},
]
DESIGNS = ("generalist", "router", "supervisor")


def grade(case: dict, answer: str, shared: Shared) -> list:
    return [contains(answer, case["must_include"], []), refund_outcome(shared.trajectory, case["refund"]),
            arguments(shared.trajectory)]


def table() -> None:
    print("Same tickets, three designs (offline estimates; --local runs them on a real model)\n")
    print(f"  {'design':<12} {'answered':<10} {'calls':>5} {'tokens':>7} {'cost $':>9} {'latency':>8}")
    for name, design in zip(DESIGNS, (generalist, routed, supervisor)):
        meter, answered = Meter(), 0
        for case in TICKETS:
            shared = Shared()
            answer = design(case["text"], meter, shared)
            answered += all(check.passed for check in grade(case, answer, shared))
        print(f"  {name:<12} {f'{answered}/{len(TICKETS)}':<10} {meter.calls:>5} {meter.tokens:>7} "
              f"{meter.cost:>9.5f} {meter.latency_ms / 1000:>7.1f}s")
    print("\n  The router misses the second half of a two-part ticket; the supervisor gets it, at a price.")


def failure() -> None:
    ticket = TICKETS[2]["text"]
    for title, faults in (("refunds specialist times out after doing the refund; the retry must not refund twice",
                           Faults(after_effect={"refunds"})),
                          ("shipping specialist stays down; the refund still goes through",
                           Faults(broken={"shipping"}))):
        shared = Shared()
        print(f"== {title}")
        answer = supervisor(ticket, Meter(), shared, faults=faults, log=lambda line: print(f"  {line}"))
        print(f"  answer    {answer}")
        print(f"  refunds   {shared.refunds}   escalated to a person: {shared.escalated or 'nothing'}\n")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    if "--local" in sys.argv:
        import local_agents
        local_agents.main(TICKETS, grade, failure_only=sys.argv[1:2] == ["failure"])
    elif sys.argv[1:] == ["failure"]:
        failure()
    else:
        table()
