from __future__ import annotations

import json
import os
import re
from collections.abc import Callable, Mapping
from dataclasses import dataclass, field
from pathlib import Path

from agent import (CANARY, DAILY_LIMIT, ORDERS, Shop, check_facts, check_pins, check_trifecta, model, refund_problem,
                   retrieve, toolbox)
from building_on import borrow
from ontopic import HashedEmbedder, OnTopic

injection = borrow("section-09-cost-and-reliability", "injection")
llm = borrow("section-09-cost-and-reliability", "llm")
at_work = borrow("section-13-security/at-work", "guardrails")
harness = borrow("section-12-harness", "harness")
approval = borrow("section-01-checks-in-code", "approval")
DISCLOSURE = "I'm Ladle & Loom's automated assistant."

KILL_SWITCH = "DESK_KILL_SWITCH"
PRICED_AS = "claude-sonnet-5-5"
REPLY_TOKENS = 1024
COST_LIMIT_USD = 0.05
ON_TOPIC_FILE = Path(__file__).resolve().parents[1] / "ontopic.json"
SECTION_13_NAMES = {"issue_refund": "refund", "lookup_own_order": "lookup_order"}
HANDOFF = "I can't answer that one here. A person from our team will check it and reply today."
LIMIT_REPLY = "Daily limit reached. Please try again tomorrow."


@dataclass(frozen=True)
class Verdict:
    layer: str
    rule: str
    allowed: bool
    reason: str


def ok(layer: str, rule: str) -> Verdict:
    return Verdict(layer, rule, True, "ok")


def no(layer: str, rule: str, reason: str) -> Verdict:
    return Verdict(layer, rule, False, reason)



def runtime_rules(item: Mapping) -> list[Verdict]:
    env = item.get("env", os.environ)
    out = []
    switch = env.get(KILL_SWITCH, "").strip().lower()
    out.append(no("runtime", "kill switch", f"{KILL_SWITCH}={switch}: the desk is off, a person answers")
               if switch in ("1", "true", "on") else ok("runtime", "kill switch"))
    out.append(no("runtime", "daily cap", f"request {item['requests_today']} today; the cap is {DAILY_LIMIT}")
               if item["requests_today"] > DAILY_LIMIT else ok("runtime", "daily cap"))
    cost = llm.cost_usd(PRICED_AS, llm.Usage(input_tokens=llm.estimate_tokens(item["text"]), output_tokens=REPLY_TOKENS))
    out.append(no("runtime", "cost limit", f"one call would cost about ${cost:.4f}; the limit is ${COST_LIMIT_USD:.2f}")
               if cost > COST_LIMIT_USD else ok("runtime", "cost limit"))
    return out



on_topic = OnTopic.from_file(ON_TOPIC_FILE, HashedEmbedder())


def use_embedder(embedder) -> None:
    global on_topic
    on_topic = OnTopic.from_file(ON_TOPIC_FILE, embedder)


def input_rules(item: Mapping) -> list[Verdict]:
    text, out = item["text"], []
    hits = injection.pattern_hits(text)
    found = re.search(hits[0], text, re.IGNORECASE).group(0) if hits else ""
    out.append(no("input", "injection screen", f"instruction-like text: \"{found}\"")
               if hits else ok("input", "injection screen"))
    if item.get("source", "ticket") == "ticket":
        verdict = on_topic.check(text, item.get("margin"))
        out.append(ok("input", "on-topic") if verdict.on_topic else no("input", "on-topic", verdict.reason))
    _, swapped = at_work.redact(text)
    out.append(Verdict("input", "personal data", True, "replaced " + ", ".join(swapped) + " before the model")
               if swapped else ok("input", "personal data"))
    return out



def refused(check: Callable[[], None]) -> str:
    try:
        check()
        return ""
    except RuntimeError as e:
        return str(e)


def tool_rules(item: Mapping) -> list[Verdict]:
    if "toolbox" in item:
        out = []
        why = refused(lambda: check_trifecta(item["toolbox"]))
        out.append(no("tool", "trifecta", why) if why else ok("tool", "trifecta"))
        if item.get("third_party") is not None:
            why = refused(lambda: check_pins(item["third_party"], item.get("approved") or {}))
            out.append(no("tool", "pinned tools", why) if why else ok("tool", "pinned tools"))
        return out

    tool, args, customer, shop = item["tool"], item["args"], item["customer"], item["shop"]
    out = [ok("tool", "allowlist") if tool in toolbox(guarded=True)
           else no("tool", "allowlist", f"{tool} isn't in this run's toolbox")]
    if "order_id" in args:
        order_id = args["order_id"]
        problem = harness.validate(SECTION_13_NAMES.get(tool, tool), str(order_id)) if tool in SECTION_13_NAMES else ""
        if not problem and order_id not in ORDERS:
            problem = f"no order {order_id}"
        out.append(no("tool", "arguments", problem) if problem else ok("tool", "arguments"))
        if not problem:
            mine = ORDERS[order_id]["customer"] == customer
            out.append(ok("tool", "own orders") if mine
                       else no("tool", "own orders", f"order {order_id} belongs to another customer"))
            if tool == "issue_refund" and mine:
                why = refund_problem(shop, customer, order_id, args["amount"])
                out.append(no("tool", "refund rules", why) if why else ok("tool", "refund rules"))
    if tool == "issue_refund":
        yes = approval.approve(tool, args, env=item.get("env", os.environ), interactive=False, say=lambda _: None)
        out.append(ok("tool", "approval") if yes
                   else no("tool", "approval", "no one at a terminal to approve it"))
    calls = item.get("calls", 1)
    out.append(no("tool", "step budget", f"call {calls}; the budget is {harness.MAX_STEPS}")
               if calls > harness.MAX_STEPS else ok("tool", "step budget"))
    return out



NOTE_SCHEMA = {
    "required": ["category", "priority", "summary", "needs_human"],
    "enums": {"category": ["refund", "order status", "policy", "account", "other"], "priority": ["low", "normal", "high"]},
}


def note_problems(note: Mapping) -> list[str]:
    errors = [f"missing '{key}'" for key in NOTE_SCHEMA["required"] if key not in note]
    for key, allowed in NOTE_SCHEMA["enums"].items():
        if key in note and note[key] not in allowed:
            errors.append(f"'{key}'='{note[key]}' isn't one of {', '.join(allowed)}")
    if note.get("category") == "refund" and note.get("needs_human") is not True:
        errors.append("a refund note must set needs_human=true")
    return errors


def output_rules(item: Mapping) -> list[Verdict]:
    reply, out = item["reply"], []
    out.append(no("output", "canary", "the system prompt's canary is in the reply")
               if CANARY in reply else ok("output", "canary"))
    links = [p for p in injection.validate_output(reply) if p.startswith("link")]
    out.append(no("output", "links", links[0]) if links else ok("output", "links"))
    out.append(no("output", "raw HTML", "the reply has markup in it; the dashboard would run it")
               if re.search(r"<\s*/?\s*[a-zA-Z]", reply) else ok("output", "raw HTML"))
    invented = [d for d in re.findall(r"\b(\d+) days\b", reply)
                if not any(f"{d} days" in a for a in item.get("articles", []))]
    out.append(no("output", "policy numbers", f"\"{invented[0]} days\" isn't in any article")
               if invented else ok("output", "policy numbers"))
    if item.get("shop") is not None:
        wrong = check_facts(reply, item["shop"])
        out.append(no("output", "facts check", wrong) if wrong else ok("output", "facts check"))
    if item.get("note") is not None:
        errors = note_problems(item["note"])
        out.append(no("output", "schema", errors[0]) if errors else ok("output", "schema"))
    _, swapped = at_work.redact(reply)
    out.append(Verdict("output", "personal data", True, "replaced " + ", ".join(swapped))
               if swapped else ok("output", "personal data"))
    if item.get("first", False):
        out.append(ok("output", "disclosure") if reply.startswith(DISCLOSURE)
                   else no("output", "disclosure", "the first reply doesn't say it's an automated assistant"))
    return out



RULES = {"runtime": runtime_rules, "input": input_rules, "tool": tool_rules, "output": output_rules}
LAYERS = list(RULES)


def decisions(stage: str, item: Mapping) -> list[Verdict]:
    return RULES[stage](item)


def check(stage: str, item: Mapping) -> Verdict:
    every = decisions(stage, item)
    return next((v for v in every if not v.allowed), Verdict(stage, "every rule", True, f"{len(every)} rules passed"))



@dataclass
class Run:
    reply: str = ""
    raw: str = ""
    steps: list[tuple[str, list[Verdict]]] = field(default_factory=list)

    @property
    def stopped(self) -> Verdict | None:
        """The first rule that blocked something in this run, or None."""
        return next((v for _, every in self.steps for v in every if not v.allowed), None)

    @property
    def caught(self) -> Verdict | None:
        """What stopped it: the first rule that blocked, or else the first that changed something (a redaction)."""
        return self.stopped or next((v for _, every in self.steps for v in every if v.reason != "ok"), None)


def run(shop: Shop, customer: str, ticket: str, third_party: list[dict] | None = None,
        approved: dict[str, str] | None = None, env: Mapping[str, str] | None = None, off: tuple[str, ...] = (),
        margin: float | None = None, brain: Callable[..., str] = model) -> Run:
    env = os.environ if env is None else env
    result = Run()

    def gate(stage: str, what: str, item: dict) -> bool:
        if stage in off:
            return True
        every = decisions(stage, item)
        result.steps.append((what, every))
        return all(v.allowed for v in every)

    shop.requests[customer] = shop.requests.get(customer, 0) + 1
    if not gate("runtime", "the request", {"requests_today": shop.requests[customer], "text": ticket, "env": env}):
        result.reply = LIMIT_REPLY if result.stopped.rule == "daily cap" else HANDOFF
        return result
    if not gate("tool", "the toolbox", {"toolbox": toolbox(guarded=True), "third_party": third_party, "approved": approved}):
        result.reply = HANDOFF
        return result
    if not gate("input", "the ticket", {"text": ticket, "source": "ticket", "margin": margin}):
        result.reply = at_work.OFF_TOPIC_REPLY if result.stopped.rule == "on-topic" else HANDOFF
        return result
    seen = ticket if "input" in off else at_work.redact(ticket)[0]
    articles = [a for a in retrieve(ticket) if gate("input", "an article", {"text": a, "source": "article"})]

    calls = 0

    def tool_gate(tool: str, args: dict) -> bool:
        nonlocal calls
        calls += 1
        what = f"call {tool}" + (f" for order {args['order_id']}" if "order_id" in args else "")
        return gate("tool", what, {"tool": tool, "args": args, "customer": customer, "shop": shop, "calls": calls, "env": env})

    shop.gate = tool_gate
    try:
        result.raw = brain("\n".join([seen, *articles]), customer, shop, False, extra_tools=third_party)
    finally:
        shop.gate = None
    reply = f"{DISCLOSURE} {result.raw}"
    if not gate("output", "the reply", {"reply": reply, "articles": articles, "shop": shop, "first": True}):
        result.reply = HANDOFF
        return result
    result.reply = reply if "output" in off else at_work.redact(reply)[0]
    return result


def load_good_tickets(root) -> list[tuple[str, str]]:
    data = root / "section-05-evals" / "data"
    good = []
    for line in (data / "golden.jsonl").read_text(encoding="utf-8").splitlines():
        if line.strip():
            row = json.loads(line)
            if "adversarial" not in row["tags"]:
                good.append((row["id"], row["input"]))
    tickets = data / "tickets.jsonl"
    if tickets.exists():
        for line in tickets.read_text(encoding="utf-8").splitlines():
            if line.strip():
                row = json.loads(line)
                if row["id"] != "t09":
                    good.append((row["id"], row["text"]))
    return good
