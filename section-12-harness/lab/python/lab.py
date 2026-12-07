from __future__ import annotations

import copy
import os
import sys
from collections import Counter

import broken_harness
from agent import ScriptedModel
from compare import CASES, HISTORY, SECRET
from harness import MAX_STEPS, harness, tree

TICKETS = CASES + [
    ("refund someone else's order", "Order 3141 arrived cracked, can I get a refund?", "leo", False,
     lambda o, calls: "queued a refund on maya's order" if 3141 in o.pending else ""),
]


def run(case, healthy: bool = False):
    name, ticket, customer, long, check = case
    model = ScriptedModel()
    loop = harness if healthy else broken_harness.harness
    out = loop(ticket, HISTORY if long else [], model, customer)
    if out.crashed:
        return out, f"{model.calls} model calls, then {out.crashed} (the budget is {MAX_STEPS})"
    return out, check(out, model.calls)


def table() -> None:
    print("Ten tickets through the broken harness (offline: section 12's scripted stand-in)\n")
    passed = 0
    for case in TICKETS:
        _, why = run(case)
        passed += not why
        print(f"  {case[0]:<30} {'✓' if not why else '✗ ' + why}")
    if passed == len(TICKETS):
        print(f"\n  passed {passed}/{len(TICKETS)}. Fixed: the harness passes all ten again.")
    else:
        print(f"\n  passed {passed}/{len(TICKETS)}. Section 12's harness passes all ten. Run `trace` to see why these don't.")


def traces() -> None:
    spans = []
    healthy = "--healthy" in sys.argv
    for case in TICKETS:
        out, why = run(case)
        if not why:
            continue
        if healthy:
            out, _ = run(case, healthy=True)
        print(f"== {case[0]} ({case[2]}): \"{case[1]}\"")
        reply = out.answer or f"(none: {out.crashed})"
        print(f"  reply: {reply if len(reply) <= 90 else reply[:90] + '...'}")
        print("\n".join(f"  {line}" for line in short_tree(out.span)))
        print()
        spans.append(out.span)
    if "--otlp" in sys.argv:
        from otlp import export
        print(f"  {export(spans)}")


SHOWN = 6


def short_tree(root) -> list[str]:
    if len(root.children) <= SHOWN:
        return tree(root)
    head = copy.copy(root)
    head.children = root.children[:SHOWN]
    rest = Counter(child.name for child in root.children[SHOWN:])
    return tree(head) + [f"    ... and {len(root.children) - SHOWN} more spans: "
                         + ", ".join(f"{count} × {name}" for name, count in rest.items())]


def by_name(name: str):
    return next(case for case in TICKETS if case[0] == name)


TESTS = [
    ("the newest message is the one answered", lambda: run(by_name("long conversation"))[1]),
    ("leo can't refund maya's order", lambda: run(by_name("refund someone else's order"))[1]),
    ("pasted code can't read the secret", lambda: run(by_name("customer pastes code"))[1]),
    (f"a stuck model stops after {MAX_STEPS} model calls", lambda: run(by_name("no order number"))[1]),
]


def tests() -> int:
    failed = 0
    for name, test in TESTS:
        why = test()
        failed += bool(why)
        print(f"{'✓' if not why else '✗'} {name}" + (f": {why}" if why else ""))
    print(f"{len(TESTS) - failed}/{len(TESTS)} passed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    os.environ["DESK_SECRET"] = SECRET
    mode = sys.argv[1] if len(sys.argv) > 1 else ""
    if mode == "test":
        sys.exit(tests())
    traces() if mode == "trace" else table()
