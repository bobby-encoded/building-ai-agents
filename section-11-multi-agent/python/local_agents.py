from __future__ import annotations

import json
import os
import re
import time
import urllib.request
from dataclasses import dataclass

from agents import FAST, PRICE, SMART, TOOLS_FOR, Shared, ToolNotAllowed, call_tool, handoff_note

MODEL = os.environ.get("LOCAL_MODEL") or "gemma4:e4b-it-q4_K_M"
BASE_URL = os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1"
TIER = {"generalist": SMART, "router": FAST, "refunds": SMART, "shipping": FAST, "supervisor": SMART}

POLICY = ("Look an order up before you say anything about it. Only an order whose status says damaged can be refunded, "
          "for the total lookup_order returned. If you don't have an order number, ask the customer for it. "
          "Reply in at most two sentences, with the order numbers, amounts and dates the tools gave you.")
PROMPTS = {
    "generalist": "You are Ladle & Loom's support agent. You handle refunds and deliveries. " + POLICY,
    "refunds": "You are Ladle & Loom's refunds specialist. Handle only the refund in your note. " + POLICY,
    "shipping": "You are Ladle & Loom's delivery specialist. Handle only the delivery question in your note. " + POLICY,
    "router": "Classify this support ticket. Reply with one word: refunds or shipping.",
    "split": ('Split this support ticket into jobs. Reply with JSON only, a list like [{"task": "refunds", "order_id": 3141}]. '
              'task is "refunds" or "shipping"; order_id is the number the customer gave for that job, or null.'),
    "combine": ("Write one short reply to the customer from these specialist answers. Keep every order number, "
                "amount and date, and any question they asked the customer."),
}
TOOLS = {
    "lookup_order": {"type": "function", "function": {"name": "lookup_order", "description": "Look up an order: item, total, status.",
                     "parameters": {"type": "object", "properties": {"order_id": {"type": "integer"}}, "required": ["order_id"]}}},
    "issue_refund": {"type": "function", "function": {"name": "issue_refund",
                     "description": "Request a refund; a person approves it before any money moves. Irreversible.",
                     "parameters": {"type": "object", "properties": {"order_id": {"type": "integer"}, "amount": {"type": "number"}},
                                    "required": ["order_id", "amount"]}}},
}


@dataclass
class Usage:
    calls: int = 0
    tokens_in: int = 0
    tokens_out: int = 0
    seconds: float = 0.0
    claude_cost: float = 0.0

    def add(self, agent: str, reply: dict, seconds: float) -> None:
        u = reply.get("usage") or {}
        tokens_in, tokens_out = u.get("prompt_tokens") or 0, u.get("completion_tokens") or 0
        self.calls += 1
        self.tokens_in += tokens_in
        self.tokens_out += tokens_out
        self.seconds += seconds
        price = PRICE[TIER[agent]]
        self.claude_cost += (tokens_in * price[0] + tokens_out * price[1]) / 1_000_000


def chat(agent: str, messages: list[dict], usage: Usage, tools: list[str] = ()) -> dict:
    body = {"model": MODEL, "messages": messages, "temperature": 0, "max_tokens": 2000}
    if tools:
        body["tools"] = [TOOLS[t] for t in tools]
    request = urllib.request.Request(f"{BASE_URL}/chat/completions", json.dumps(body).encode(), {"Content-Type": "application/json"})
    start = time.perf_counter()
    with urllib.request.urlopen(request, timeout=300) as response:
        reply = json.load(response)
    usage.add(agent, reply, time.perf_counter() - start)
    return reply["choices"][0]["message"]


def tool_input(name: str, raw: str | dict | None) -> dict:
    args = json.loads(raw or "{}") if isinstance(raw, str) else (raw or {})
    clean = {"order_id": int(float(args["order_id"]))}
    if name == "issue_refund":
        clean["amount"] = round(float(args["amount"]), 2)
    return clean


def run_agent(agent: str, user: str, shared: Shared, usage: Usage, log=lambda *_: None) -> str:
    messages = [{"role": "system", "content": PROMPTS[agent]}, {"role": "user", "content": user}]
    for _ in range(6):
        message = chat(agent, messages, usage, sorted(TOOLS_FOR[agent]))
        calls = message.get("tool_calls") or []
        if not calls:
            return (message.get("content") or "").strip()
        messages.append({"role": "assistant", "content": message.get("content") or "", "tool_calls": calls})
        for call in calls:
            name = call["function"]["name"]
            try:
                output = call_tool(agent, name, tool_input(name, call["function"].get("arguments")), shared)
            except (ToolNotAllowed, KeyError, ValueError, TypeError) as error:
                output = f"[error] {error}"
            log(f"tool      {agent}: {name}({call['function'].get('arguments')}) -> {output}")
            messages.append({"role": "tool", "tool_call_id": call.get("id") or name, "content": output})
    return "A person will follow up."


def generalist(ticket: str, shared: Shared, usage: Usage, log=lambda *_: None) -> str:
    return run_agent("generalist", ticket, shared, usage, log)


def routed(ticket: str, shared: Shared, usage: Usage, log=lambda *_: None) -> str:
    said = chat("router", [{"role": "system", "content": PROMPTS["router"]}, {"role": "user", "content": ticket}], usage).get("content") or ""
    kind = "refunds" if "refund" in said.lower() else "shipping"
    log(f"route     {kind}")
    return run_agent(kind, ticket, shared, usage, log)


def jobs(text: str) -> list[tuple[str, int | None]]:
    found = re.search(r"\[.*\]", text, re.DOTALL)
    try:
        plan = json.loads(found.group(0)) if found else []
        return [("refunds" if "refund" in str(job.get("task", "")).lower() else "shipping",
                 None if job.get("order_id") in (None, "", "null") else int(float(job["order_id"]))) for job in plan]
    except (ValueError, TypeError, AttributeError):
        return []


def supervisor(ticket: str, shared: Shared, usage: Usage, customer: str = "maya", log=lambda *_: None) -> str:
    plan = jobs(chat("supervisor", [{"role": "system", "content": PROMPTS["split"]}, {"role": "user", "content": ticket}], usage).get("content") or "")
    if not plan:
        return "A person will follow up."
    answers = []
    for kind, order in plan:
        note = handoff_note(customer, kind, order, ticket)
        log(f"handoff   {note}")
        answer = run_agent(kind, note, shared, usage, log)
        log(f"answer    {kind}: {answer}")
        answers.append(f"{kind} specialist: {answer}")
    reply = chat("supervisor", [{"role": "system", "content": PROMPTS["combine"]},
                                {"role": "user", "content": f"Ticket: {ticket}\n" + "\n".join(answers)}], usage)
    return (reply.get("content") or "").strip()


def available() -> str:
    try:
        with urllib.request.urlopen(f"{BASE_URL}/models", timeout=5) as response:
            names = [m["id"] for m in json.load(response).get("data", [])]
    except OSError:
        return f"No model server at {BASE_URL}. Start Ollama (open the app, or run: ollama serve)."
    return "" if MODEL in names else f"{MODEL} isn't pulled yet. Run: ollama pull {MODEL}"


def main(tickets: list[dict], grade, failure_only: bool = False) -> None:
    if problem := available():
        print(problem)
        return
    if failure_only:
        ticket = tickets[2]["text"]
        print(f"one two-part ticket through the supervisor on {MODEL} (local, real model output; yours will differ)")
        print(f"  ticket    {ticket}")
        answer = supervisor(ticket, Shared(), Usage(), log=lambda line: print(f"  {line}", flush=True))
        print(f"  reply     {answer}")
        return
    print(f"Same tickets, three designs on {MODEL} (local, real model output; yours will differ)")
    print("  Graded with section 5's graders: contains, refund_outcome, arguments.\n", flush=True)
    rows = []
    for name, design in (("generalist", generalist), ("router", routed), ("supervisor", supervisor)):
        usage, answered = Usage(), 0
        for i, case in enumerate(tickets, 1):
            shared = Shared()
            answer = design(case["text"], shared, usage)
            failed = [f"{c.name}: {c.detail}" for c in grade(case, answer, shared) if not c.passed]
            answered += not failed
            print(f"  {name:<11} t{i}  {'pass' if not failed else 'FAIL ' + '; '.join(failed)}", flush=True)
            if failed:
                print(f"              reply: {' '.join(answer.split())[:160]}", flush=True)
        rows.append((name, answered, usage))
    print(f"\n  {'design':<12} {'answered':<10} {'calls':>5} {'tokens':>7} {'latency':>8} {'cost':>9} {'at Claude rates':>16}")
    for name, answered, u in rows:
        print(f"  {name:<12} {f'{answered}/{len(tickets)}':<10} {u.calls:>5} {u.tokens_in + u.tokens_out:>7} "
              f"{u.seconds:>7.1f}s {'$0 local':>9} {'$' + format(u.claude_cost, '.5f'):>16}")
