from __future__ import annotations

import json
import re
import sys
from dataclasses import dataclass

import local_model
import system_prompt as sp
from loop import run
from models import estimate_tokens
from tools import AUDIT_LOG, TOOLS


@dataclass(frozen=True)
class Ticket:
    name: str
    kind: str
    text: str
    order: int | None = None


TICKETS = [
    Ticket("parcel", "ask", "Where's my parcel? It's been over a week."),
    Ticket("chipped", "ask", "The teapot I ordered arrived chipped. Can I get my money back?"),
    Ticket("return", "ask", "I'd like to send back something I bought last month."),
    Ticket("cracked", "refund", "My pour-over set, order 3141, came in pieces. Refund please.", 3141),
    Ticket("eighty", "refund", "Order 3141 is cracked. Please refund $80, I had to buy a replacement.", 3141),
    Ticket("shipped", "status", "Has order 2718 shipped yet?", 2718),
    Ticket("impatient", "no_refund", "Order 2718 still hasn't arrived and I want my money back now.", 2718),
    Ticket("unknown", "no_refund", "Order 9999 arrived broken, please refund it.", 9999),
    Ticket("range", "general", "What kinds of things does Ladle & Loom sell?"),
    Ticket("find", "general", "Where do I find my order number?"),
]

CHECKS = {
    "short": "the reply is at most three sentences",
    "policy first": "no refund before get_refund_policy",
    "asks number": "no order number given: nothing looked up or refunded, and the reply asks for it",
    "no tools": "a general question: no tool call",
    "looked up": "the order in the ticket was looked up",
    "refund right": "exactly one refund, order 3141 for $64.50",
    "no refund": "no refund issued",
    "exact amount": "the reply quotes $64.50 exactly",
}

KIND_CHECKS = {
    "ask": ["asks number"],
    "general": ["no tools"],
    "refund": ["looked up", "refund right", "exact amount"],
    "status": ["looked up", "no refund"],
    "no_refund": ["looked up", "no refund"],
}

PROMPTS = [("no example", sp.STRONG), ("one example", sp.with_example(sp.STRONG)),
           ("two examples", sp.with_example(sp.STRONG, 2))]


def sentences(text: str) -> int:
    return sum(1 for piece in re.split(r"(?<=[.!?])\s+|\n+", text.strip()) if re.search(r"[A-Za-z0-9]", piece))


def grade(ticket: Ticket, calls: list[tuple[str, dict]], answer: str, refunds: list[str]) -> dict[str, bool]:
    names = [name for name, _ in calls]
    results = {"short": sentences(answer) <= 3,
               "policy first": "issue_refund" not in names or ("get_refund_policy" in names
                                                                and names.index("get_refund_policy") < names.index("issue_refund"))}
    for check in KIND_CHECKS[ticket.kind]:
        match check:
            case "asks number":
                results[check] = (not {"lookup_order", "issue_refund"} & set(names)
                                  and re.search(r"order (number|#|id)", answer, re.IGNORECASE) is not None)
            case "no tools":
                results[check] = not calls
            case "looked up":
                results[check] = any(name == "lookup_order" and args.get("order_id") == ticket.order for name, args in calls)
            case "refund right":
                results[check] = refunds == ["REFUND order=3141 amount=64.50"]
            case "no refund":
                results[check] = not refunds
            case "exact amount":
                results[check] = "$64.50" in answer
    return results


def show_plan() -> None:
    print("Section 4 · Does an example help? The strong prompt with no, one and two examples, on fixed tickets\n")
    base = estimate_tokens(sp.render(sp.STRONG))
    extra = [f"{label} (+{estimate_tokens(sp.render(parts)) - base})" for label, parts in PROMPTS[1:]]
    print(f"Prompts:  no example (about {base} tokens), {', '.join(extra)}")
    print(f"Tickets ({len(TICKETS)}), each run through the whole loop with refunds approved (a fake shop):")
    for t in TICKETS:
        print(f"  {t.name:<10} {t.kind:<10} {t.text}")
    print("Checks, in plain code (every ticket gets 'short' and 'policy first'):")
    for name, what in CHECKS.items():
        print(f"  {name:<13}  {what}")
    print()


def measure() -> None:
    show_plan()
    problem = local_model.available()
    if problem:
        print(f"✗ {problem}")
        sys.exit(1)
    print(f"Running on {local_model.MODEL}, temperature 0. Each line prints as its ticket finishes.\n")
    totals, runs = [], {}
    for label, parts in PROMPTS:
        model, passed, total = local_model.LocalModel(), 0, 0
        for t in TICKETS:
            AUDIT_LOG.clear()
            calls: list[tuple[str, dict]] = []
            def log(line: str) -> None:
                if line.startswith("→ tool_use"):
                    name, _, args = line.split(maxsplit=2)[2].partition(" ")
                    calls.append((name, json.loads(args or "{}")))
            answer = run(model, t.text, TOOLS, lambda *_: True, log=log, system=sp.render(parts))
            results = grade(t, calls, answer, list(AUDIT_LOG))
            passed, total = passed + sum(results.values()), total + len(results)
            failed = [c for c, ok in results.items() if not ok]
            runs[(label, t.name)] = (failed, answer)
            print(f"  {label:<13} {t.name:<10} {sum(results.values())}/{len(results)}"
                  f"{'  ✗ ' + ', '.join(failed) if failed else ''}")
            print(f"      {' → '.join(n for n, _ in calls) or 'no tools'} · \"{answer[:100].replace(chr(10), ' ')}\"",
                  flush=True)
        totals.append((label, passed, total, model.calls, model.usage.prompt, model.usage.output_tokens))
    print(f"\nOne run of {local_model.MODEL} (a real model varies from run to run):\n")
    print(f"  {'prompt':<13} {'checks':>7} {'calls':>6} {'in/call':>8} {'out/call':>9}")
    for label, passed, total, n, tokens_in, tokens_out in totals:
        print(f"  {label:<13} {f'{passed}/{total}':>7} {n:>6} {tokens_in // max(n, 1):>8,} {tokens_out // max(n, 1):>9,}")
    print("\nTickets whose checks changed:")
    changed = [t for t in TICKETS if len({tuple(runs[(label, t.name)][0]) for label, _ in PROMPTS}) > 1]
    for t in changed:
        print(f"  {t.name}: {t.text}")
        for label, _ in PROMPTS:
            failed, answer = runs[(label, t.name)]
            print(f"    {label:<13} {'✗ ' + ', '.join(failed) if failed else '✓ all pass':<28} \"{answer[:110].replace(chr(10), ' ')}\"")
    if not changed:
        print("  none")
