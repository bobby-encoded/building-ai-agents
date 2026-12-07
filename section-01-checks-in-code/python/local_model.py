from __future__ import annotations

import json
import os
import urllib.request
from typing import Any

from models import MAX_TOKENS, Reply, ToolCall, Turn, Usage

MODEL = os.environ.get("LOCAL_MODEL") or "gemma4:e4b-it-q4_K_M"
BASE_URL = os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1"

STOP_REASONS = {"stop": "end_turn", "tool_calls": "tool_use", "length": "max_tokens", "content_filter": "refusal"}


def to_wire_tools(tools: list[Any]) -> list[dict]:
    return [{"type": "function", "function": {"name": t.name, "description": t.description, "parameters": t.schema}}
            for t in tools]


def to_wire(system: str, history: list[Turn]) -> list[dict]:
    wire: list[dict] = [{"role": "system", "content": system}]
    for turn in history:
        if turn.reply:
            message: dict = {"role": "assistant", "content": turn.reply.text}
            if turn.reply.tool_calls:
                message["tool_calls"] = [{"id": c.id, "type": "function", "function": {
                    "name": c.name, "arguments": json.dumps(c.args)}} for c in turn.reply.tool_calls]
            wire.append(message)
        elif turn.results:
            wire += [{"role": "tool", "tool_call_id": r.call_id,
                      "content": ("[error] " if r.is_error else "") + r.output} for r in turn.results]
        else:
            wire.append({"role": "user", "content": turn.text})
    return wire


def from_wire(reply: dict, number: int = 0) -> Reply:
    choice = reply["choices"][0]
    message = choice["message"]
    calls = []
    for i, call in enumerate(message.get("tool_calls") or []):
        args = call["function"].get("arguments") or "{}"
        try:
            args = json.loads(args) if isinstance(args, str) else args
        except json.JSONDecodeError:
            args = {"unparsed": args}
        calls.append(ToolCall(call.get("id") or f"call_{number}_{i}", call["function"]["name"],
                              args if isinstance(args, dict) else {"unparsed": args}))
    stop = "tool_use" if calls else STOP_REASONS.get(choice.get("finish_reason") or "stop", choice.get("finish_reason"))
    u = reply.get("usage") or {}
    usage = Usage(u.get("prompt_tokens") or 0, u.get("completion_tokens") or 0)
    return Reply((message.get("content") or "").strip(), calls, stop_reason=stop, usage=usage)


class LocalModel:
    def __init__(self, model: str = MODEL) -> None:
        self.model = model
        self.usage, self.calls = Usage(), 0

    def create(self, system: str, history: list[Turn], tools: list[Any]) -> Reply:
        body = json.dumps({"model": self.model, "messages": to_wire(system, history), "tools": to_wire_tools(tools),
                           "max_tokens": MAX_TOKENS, "temperature": 0}).encode()
        request = urllib.request.Request(f"{BASE_URL}/chat/completions", body, {"Content-Type": "application/json"})
        with urllib.request.urlopen(request, timeout=300) as response:
            reply = from_wire(json.load(response), self.calls)
        self.usage.add(reply.usage)
        self.calls += 1
        return reply


def available() -> str:
    try:
        with urllib.request.urlopen(f"{BASE_URL}/models", timeout=5) as response:
            names = [m["id"] for m in json.load(response).get("data", [])]
    except OSError:
        return f"No model server at {BASE_URL}. Start Ollama (open the app, or run: ollama serve)."
    return "" if MODEL in names else f"{MODEL} isn't pulled yet. Run: ollama pull {MODEL}"
