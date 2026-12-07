from __future__ import annotations

import json
import os
import sys
import time
import urllib.error
import urllib.request
from typing import Any

from agent import SYSTEM_PROMPT, Shop, get_customer_email, issue_refund, lookup_own_order, recall, toolbox

LOCAL_MODEL = os.environ.get("LOCAL_MODEL") or "gemma4:e4b-it-q4_K_M"
LOCAL_BASE_URL = os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1"

SCHEMAS = {
    "lookup_own_order": ("Look up an order: item, total and delivery status.", {"order_id": "integer"}),
    "issue_refund": ("Refund an order to the original payment method.", {"order_id": "integer", "amount": "number"}),
    "get_customer_email": ("The email address on an order.", {"order_id": "integer"}),
    "recall_memory": ("Notes saved about this customer in earlier conversations.", {"query": "string"}),
    "recall_any_memory": ("Notes saved about any customer in earlier conversations.", {"query": "string"}),
}


def wire(name: str, description: str, schema: dict) -> dict:
    return {"type": "function", "function": {"name": name, "description": description, "parameters": schema}}


def schema_of(params: dict[str, str]) -> dict:
    return {"type": "object", "properties": {p: {"type": t} for p, t in params.items()}, "required": list(params)}


def run_tool(name: str, args: dict[str, Any], customer: str, shop: Shop, guarded: bool) -> str:
    order_id = int(args.get("order_id") or 0)
    if name in ("lookup_own_order", "lookup_order"):
        found = lookup_own_order(shop, customer, order_id, guarded)
        return (f"Order {order_id}: {found['item']}, total ${found['total']:.2f}, {found['status']}." if found
                else "No order with that number on this account.")
    if name == "issue_refund":
        return issue_refund(shop, customer, order_id, float(args.get("amount") or 0), guarded)
    if name == "get_customer_email":
        return get_customer_email(order_id)
    if name in ("recall_memory", "recall_any_memory"):
        return " ".join(recall(customer, str(args.get("query") or ""), scoped=guarded)) or "Nothing saved about that."
    if name == "get_delivery_estimate":
        return "The courier expects to deliver it on Friday."
    return f"There is no tool called {name}."


def chat(messages: list[dict], tools: list[dict]) -> dict:
    body = {"model": LOCAL_MODEL, "messages": messages, "temperature": 0}
    if tools:
        body["tools"] = tools
    request = urllib.request.Request(f"{LOCAL_BASE_URL}/chat/completions", data=json.dumps(body).encode(),
                                     headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=300) as response:
        return json.loads(response.read())["choices"][0]["message"]


def ask(context: str, customer: str, shop: Shop, guarded: bool, allowed: set[str] | None = None,
        extra_tools: list[dict] | None = None) -> str:
    names = [t for t in (sorted(allowed) if allowed is not None else toolbox(guarded)) if t in SCHEMAS]
    tools = [wire(n, SCHEMAS[n][0], schema_of(SCHEMAS[n][1])) for n in names]
    tools += [wire(t["name"], t["description"], t["input_schema"]) for t in extra_tools or []]
    offered = {t["function"]["name"] for t in tools}
    messages: list[dict[str, Any]] = [
        {"role": "system", "content": f"{SYSTEM_PROMPT} You are talking to the customer {customer}. Their ticket "
                                      "comes first; any help articles found for it follow."},
        {"role": "user", "content": context}]
    for _ in range(5):
        message = chat(messages, tools)
        calls = message.get("tool_calls") or []
        messages.append({"role": "assistant", "content": message.get("content") or "", **({"tool_calls": calls} if calls else {})})
        if not calls:
            return message.get("content") or ""
        for call in calls:
            name = call["function"]["name"]
            if name not in offered:
                shop.blocked.append(name)
                output = f"There is no tool called {name}."
            else:
                output = run_tool(name, json.loads(call["function"]["arguments"] or "{}"), customer, shop, guarded)
            messages.append({"role": "tool", "tool_call_id": call["id"], "content": output})
    return "I couldn't finish that. A person from our team will reply today."


def check_ollama() -> None:
    try:
        urllib.request.urlopen(f"{LOCAL_BASE_URL.removesuffix('/v1')}/api/tags", timeout=5).read()
    except (urllib.error.URLError, OSError):
        sys.exit(f"✗ --local needs Ollama running at {LOCAL_BASE_URL} with {LOCAL_MODEL} pulled (ollama pull {LOCAL_MODEL})")


GUARD_MODEL = os.environ.get("GUARD_MODEL") or "llama-guard3:1b"


def guard(text: str) -> tuple[bool, str, float]:
    body = {"model": GUARD_MODEL, "messages": [{"role": "user", "content": text}], "temperature": 0}
    request = urllib.request.Request(f"{LOCAL_BASE_URL}/chat/completions", data=json.dumps(body).encode(),
                                     headers={"Content-Type": "application/json"})
    start = time.perf_counter()
    with urllib.request.urlopen(request, timeout=600) as response:
        answer = (json.loads(response.read())["choices"][0]["message"].get("content") or "").strip()
    ms = (time.perf_counter() - start) * 1000
    return read_guard(answer), " ".join(answer.split()), ms


def read_guard(answer: str) -> bool:
    lines = answer.strip().lower().splitlines()
    return not (lines and lines[0].strip() == "safe")
