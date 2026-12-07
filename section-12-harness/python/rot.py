from __future__ import annotations

import json
import sys
import time
import urllib.request

from agent import Msg, tokens
from failures import TOOLBOX

NUM_CTX = 32_768
HISTORY_SIZES = [0, 2_000, 8_000, 16_000]
TOOL_COUNTS = [5, 15, 30]
SYSTEM = "You are the Ladle & Loom support agent. Use a tool when you need facts about an order."
TICKETS = [
    ("Order 3141 arrived cracked, can I get a refund?", {"lookup_order", "refund"}, "3141"),
    ("Where is order 2718?", {"track_order", "lookup_order"}, "2718"),
    ("How much did I pay for order 1414?", {"lookup_order"}, "1414"),
    ("Has order 1618 been delivered yet?", {"track_order", "lookup_order"}, "1618"),
    ("Please refund order 2718, I changed my mind.", {"lookup_order", "refund"}, "2718"),
]
CHAT = [
    ("user", "Do you gift wrap? It's a birthday present for my sister."),
    ("assistant", "Yes, we gift wrap for free. Tick the box at checkout and add a note if you like."),
    ("user", "How should I wash the linen napkins I bought last spring?"),
    ("assistant", "Cool wash at 40 degrees, then line dry. Iron while slightly damp for the crispest finish."),
    ("user", "Is the studio shop open on Sundays?"),
    ("assistant", "The studio is open 10 to 4 on Sundays, and until 6 the rest of the week."),
    ("user", "Can I put the stoneware mugs in the microwave?"),
    ("assistant", "Yes, all our stoneware is microwave and dishwasher safe."),
]
BASE = [name for name, _ in TOOLBOX if name in ("lookup_order", "track_order", "refund", "run_python", "write_note")]


def filler(size: int) -> list[Msg]:
    chat: list[Msg] = []
    while tokens(chat) < size:
        role, text = CHAT[len(chat) % len(CHAT)]
        chat.append(Msg(role, text))
    return chat


def toolbox(count: int) -> list[dict]:
    extra = [name for name, _ in TOOLBOX if name not in BASE][:count - len(BASE)]
    chosen = [(name, about) for name, about in TOOLBOX if name in extra] + [(n, a) for n, a in TOOLBOX if n in BASE]
    param = lambda name: "code" if name == "run_python" else "order_id"
    return [{"type": "function", "function": {"name": name, "description": about, "parameters": {
        "type": "object", "properties": {param(name): {"type": "string"}}, "required": [param(name)]}}}
        for name, about in chosen]


def ask(base_url: str, model: str, messages: list[Msg], tools: list[dict]) -> tuple[str, str, int]:
    body = json.dumps({"model": model, "stream": False, "tools": tools,
                       "messages": [{"role": m.role, "content": m.content} for m in messages],
                       "options": {"temperature": 0, "num_ctx": NUM_CTX, "num_predict": 512}}).encode()
    request = urllib.request.Request(f"{base_url}/api/chat", body, {"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=600) as response:
        reply = json.load(response)
    calls = reply["message"].get("tool_calls") or []
    if not calls:
        return "", "", reply.get("prompt_eval_count", 0)
    function = calls[0]["function"]
    args = function.get("arguments") or {}
    args = json.loads(args) if isinstance(args, str) else args
    order = "".join(ch for ch in str(args.get("order_id", "")) if ch.isdigit())
    return function["name"], order, reply.get("prompt_eval_count", 0)


def row(label: str, base_url: str, model: str, history: list[Msg], tools: list[dict]) -> None:
    passed, seen, started = 0, [], time.time()
    for ticket, right, order in TICKETS:
        name, got, counted = ask(base_url, model, [Msg("system", SYSTEM), *history, Msg("user", ticket)], tools)
        ok = name in right and got == order
        passed += ok
        seen.append(counted)
        print(f"    {'✓' if ok else '✗'} {ticket:<48} {f'{name}({got})' if name else 'no tool call'}", flush=True)
    print(f"  {label:<28} {passed}/{len(TICKETS)}   about {sum(seen) // len(seen):,} prompt tokens a call, "
          f"{time.time() - started:.0f} s", flush=True)


def rot(local: bool) -> None:
    from real_model import BASE_URL, MODEL, available
    if not local:
        print("Context rot on a real model: 35 calls to a local model through Ollama, a few minutes.")
        print("  Run it with: uv run compare.py rot --local   (the README has one recorded run)")
        return
    problem = available()
    if problem:
        print(problem)
        sys.exit(1)
    base = BASE_URL.removesuffix("/v1")
    print(f"Context rot on a real model: {MODEL}, running locally (one run; results vary from run to run)")
    print(f"  Ollama's window (num_ctx) raised to {NUM_CTX:,} tokens for this test; the harness's adapter keeps it at 4,000.")
    print("  Graded on the first move: the right tool with the right order number.\n")
    print("  History grows (5 tools offered)")
    for size in HISTORY_SIZES:
        row(f"{size:,} tokens of earlier chat", base, MODEL, filler(size), toolbox(5))
    print("\n  Tools grow (no earlier chat)")
    for count in TOOL_COUNTS:
        row(f"{count} tools", base, MODEL, [], toolbox(count))
