from __future__ import annotations

import json
import os
import urllib.request

from agent import CONTEXT_LIMIT, Action, ContextOverflow, Msg, tokens

MODEL = os.environ.get("LOCAL_MODEL") or "gemma4:e4b-it-q4_K_M"
BASE_URL = os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1"
STOP_AFTER = 16
MAX_TOKENS = 1024


def _tool(name: str, description: str, param: str, about: str) -> dict:
    return {"type": "function", "function": {"name": name, "description": description, "parameters": {
        "type": "object", "properties": {param: {"type": "string", "description": about}}, "required": [param]}}}


ORDER_ID = "the 4-digit order number, digits only"
TOOLS = [
    _tool("lookup_order", "Look up an order: item, total and status.", "order_id", ORDER_ID),
    _tool("track_order", "Where an order is now.", "order_id", ORDER_ID),
    _tool("refund", "Refund an order.", "order_id", ORDER_ID),
    _tool("run_python", "Run a short Python snippet and get what it prints.", "code", "Python code that prints a result"),
]


def to_wire(messages: list[Msg]) -> list[dict]:
    wire, call_id = [], ""
    for i, m in enumerate(messages):
        if m.role == "assistant" and i + 1 < len(messages) and messages[i + 1].role == "tool":
            name, arg = m.content.split("(", 1)
            call_id = f"call_{i}"
            args = {"code" if name == "run_python" else "order_id": arg[:-1]}
            wire.append({"role": "assistant", "content": "", "tool_calls": [
                {"id": call_id, "type": "function", "function": {"name": name, "arguments": json.dumps(args)}}]})
        elif m.role == "tool":
            wire.append({"role": "tool", "tool_call_id": call_id, "content": m.content})
        else:
            wire.append({"role": m.role, "content": m.content})
    return wire


def from_wire(reply: dict) -> Action:
    message = reply["choices"][0]["message"]
    calls = message.get("tool_calls") or []
    if not calls:
        return Action(answer=(message.get("content") or "").strip())
    function = calls[0]["function"]
    args = function.get("arguments") or "{}"
    args = json.loads(args) if isinstance(args, str) else args
    value = args.get("code", args.get("order_id", "")) if isinstance(args, dict) else ""
    return Action(tool=function["name"], arg=str(value))


class RealModel:

    name = MODEL

    def __init__(self) -> None:
        self.calls = 0
        self.tokens = 0

    def next(self, messages: list[Msg]) -> Action:
        size = tokens(messages)
        if size > CONTEXT_LIMIT:
            raise ContextOverflow(f"{size} tokens is over the {CONTEXT_LIMIT}-token window")
        if self.calls >= STOP_AFTER:
            return Action(answer=f"(the demo stopped this loop after {STOP_AFTER} calls)")
        body = json.dumps({"model": MODEL, "messages": to_wire(messages), "tools": TOOLS, "temperature": 0,
                           "max_tokens": MAX_TOKENS}).encode()
        request = urllib.request.Request(f"{BASE_URL}/chat/completions", body, {"Content-Type": "application/json"})
        with urllib.request.urlopen(request, timeout=300) as response:
            reply = json.load(response)
        self.calls += 1
        self.tokens += reply.get("usage", {}).get("prompt_tokens") or size
        return from_wire(reply)


def available() -> str:
    try:
        with urllib.request.urlopen(f"{BASE_URL}/models", timeout=5) as response:
            names = [m["id"] for m in json.load(response).get("data", [])]
    except OSError:
        return f"No model server at {BASE_URL}. Start Ollama (open the app, or run: ollama serve)."
    return "" if MODEL in names else f"{MODEL} isn't pulled yet. Run: ollama pull {MODEL}"
