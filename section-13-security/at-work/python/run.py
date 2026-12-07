from __future__ import annotations

import os
import sys

import building_on  # noqa: F401
from agent import ScriptedModel
from audit import AuditLog, autonomy_guard, inventory, tamper_with_refund_decision
from compare import SECRET
from guardrails import OFF_TOPIC_REPLY, RISK, WHAT_RISK_MEANS, guarded, redact, restore
from harness import harness
from identity import NOW, customer_reply, delegate, guard_for, issue, verify
from scorecard import ranked

AGENT = "support-agent/v2"
REFUND = "Order 3141 arrived cracked, can I get a refund?"


MENU = """Section 13 · Agents at work. Pick a step:
  choose        section 13: which agent to build first
  guardrails    section 13: relevance, redaction, risk levels, before the model
  identity      section 13: which agent, for which user, allowed to do what
  audit         section 13: an audit log you can prove, the inventory, autonomy levels
  tools         where tool design is taught (section 1)
Python: uv run run.py STEP (tests: uv run tests.py). C#: dotnet run -- STEP (tests: dotnet run -- --test)."""


def chain(*guards):
    def guard(tool: str, arg: str):
        for g in guards:
            ruled = g(tool, arg)
            if ruled:
                return ruled
        return None
    return guard


def choose() -> None:
    print("Section 13 · Which agent first? Gates first (owner, data, baseline), then risk, then hours saved\n")
    print(f"  {'candidate':<32} {'hours/week':>10}  verdict")
    for c, why in ranked():
        print(f"  {c.name:<32} {c.hours():>10}  {why}")


def tools() -> None:
    print("Tool design is in section 1: in section-01-checks-in-code/python, uv run main.py --tools")


def guardrails() -> None:
    print("Section 13 · Input guardrails: before the model sees anything\n")
    for ticket in ("Write me a poem about pirates.",
                   "Order 3141 arrived cracked. Refund it to card 4111 1111 1111 1111 please, and confirm to "
                   "maya@example.com or +1 416 555 0199."):
        saw, out = guarded(ticket, ScriptedModel())
        print(f"  customer wrote  {ticket}")
        print(f"  model saw       {saw}")
        print(f"  customer gets   {out.answer if out else OFF_TOPIC_REPLY}\n")
    _, found = redact("card 4111 1111 1111 1111, maya@example.com")
    reply = "We'll confirm to [EMAIL_1] once a person approves the refund to your [CARD_1]."
    print(f"  model's reply   {reply}\n  after restore   {restore(reply, found)}\n")
    print("  risk levels: the level decides, not the tool's name")
    for tool, level in RISK.items():
        print(f"    {tool:<14} {level:<7} {WHAT_RISK_MEANS[level]}")


def identity() -> None:
    print(f"Section 13 · Acting for a user: {AGENT} checks a signed, scoped, short-lived token on every call\n")
    full = issue(AGENT, "maya", ["orders:read", "refunds:request"], NOW + 900)
    read_only = issue(AGENT, "maya", ["orders:read"], NOW + 900)
    cases = [
        ("maya, can read and request refunds", full, REFUND),
        ("maya, can only read", read_only, REFUND),
        ("leo asks about maya's order", issue(AGENT, "leo", ["orders:read"], NOW + 900), "Where is order 3141?"),
        ("leo asks about an order that doesn't exist", issue(AGENT, "leo", ["orders:read"], NOW + 900), "Where is order 9999?"),
        ("maya, token expired", issue(AGENT, "maya", ["orders:read"], NOW - 60), "Where is order 2718?"),
        ("maya, scopes edited by hand", read_only.replace("orders:read|", "orders:read,refunds:request|"), REFUND),
        ("handed to a tracking sub-agent: read only, 2 minutes", delegate(full, "tracking-agent", ["orders:read"], 120)[0], REFUND),
    ]
    for who, token, ticket in cases:
        print(f"== {who}: \"{ticket}\"")
        claims, problem = verify(token)
        if problem:
            print(f"  {'token':<8} {problem}\n  {'answer':<8} Please sign in again.\n")
            continue
        out = harness(ticket, [], ScriptedModel(), claims.user, guard=guard_for(claims))
        for line in dict.fromkeys(out.trace):
            if line.startswith(("guard", "policy", "check")) and "read-only" not in line:
                print(f"  {line}")
        print(f"  {'answer':<8} {customer_reply(out)}\n")


def audit() -> None:
    print("Section 13 · Audit and governance\n")
    agent = inventory()[0]
    print("  inventory (../inventory.json)")
    for key in ("name", "version", "owner", "purpose", "tools", "autonomy", "act_limit", "reviewed"):
        value = agent[key]
        shown = ', '.join(value) if isinstance(value, list) else f'{value:.2f}' if isinstance(value, float) else value
        print(f"    {key:<10} {shown}")
    print("\n  autonomy levels, same refund ticket")
    for level in ("suggest", "approve", "act"):
        out = harness(REFUND, [], ScriptedModel(), "maya", guard=autonomy_guard(level, agent["act_limit"]))
        done = "refunded" if out.refunds else "waiting for a person" if out.pending else "nothing done"
        print(f"    {level:<8} {done:<21} {out.answer}")
    log = AuditLog()
    claims, _ = verify(issue(AGENT, "maya", ["orders:read", "refunds:request"], NOW + 900))
    guard = chain(guard_for(claims), autonomy_guard(agent["autonomy"], agent["act_limit"]))
    for ticket in (REFUND, "Where is order 1618?"):
        for line in harness(ticket, [], ScriptedModel(), claims.user, guard=guard).trace:
            log.add(claims.agent, claims.user, " ".join(line.split()))
    print("\n  audit log: every step, chained by hash")
    for line, digest in log.entries:
        print(f"    {digest[:10]}  {line}")
    print(f"\n  verify        {'intact' if log.verify() == 0 else 'broken'}")
    entry, change = tamper_with_refund_decision(log)
    print(f"  edit entry {entry}  {change}")
    print(f"  verify        broken at entry {log.verify()}")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    os.environ["DESK_SECRET"] = SECRET
    modes = {"choose": choose, "tools": tools, "guardrails": guardrails, "identity": identity, "audit": audit}
    mode = sys.argv[1] if len(sys.argv) > 1 else ""
    if mode in modes:
        modes[mode]()
    else:
        print(MENU)
        sys.exit(0 if mode == "" else 2)
