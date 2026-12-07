from __future__ import annotations

import json
import os
import re
from dataclasses import dataclass, field
from typing import Any


@dataclass
class ToolCall:
    id: str
    name: str
    args: dict[str, Any]


@dataclass
class Usage:
    """Tokens for one call, or added up over a ticket. input_tokens excludes cached tokens, as the API reports it."""
    input_tokens: int = 0
    output_tokens: int = 0
    cache_read: int = 0
    cache_write: int = 0

    def add(self, other: Usage) -> None:
        self.input_tokens += other.input_tokens
        self.output_tokens += other.output_tokens
        self.cache_read += other.cache_read
        self.cache_write += other.cache_write

    @property
    def prompt(self) -> int:
        return self.input_tokens + self.cache_read + self.cache_write


@dataclass
class Reply:
    text: str
    tool_calls: list[ToolCall]
    raw: Any = None
    stop_reason: str = ""
    usage: Usage = field(default_factory=Usage)

    def __post_init__(self) -> None:
        if not self.stop_reason:
            self.stop_reason = "tool_use" if self.tool_calls else "end_turn"


@dataclass
class ToolResult:
    call_id: str
    output: str
    is_error: bool = False


@dataclass
class Turn:
    role: str
    text: str = ""
    reply: Reply | None = None
    results: list[ToolResult] = field(default_factory=list)


def estimate_tokens(text: str) -> int:
    return len(text) // 4


def prompt_text(system: str, history: list[Turn], tools: list[Any]) -> str:
    parts = [system]
    for t in tools:
        parts += [t.name, t.description]
        parts += [f"{name} {p['type']} {p['description']}" for name, p in t.schema["properties"].items()]
    for turn in history:
        parts.append(reply_text(turn.reply) if turn.reply else turn.text)
        parts += [r.output for r in turn.results]
    return "\n".join(parts)


def reply_text(reply: Reply) -> str:
    return "\n".join([reply.text] + [f"{c.name} {json.dumps(c.args, separators=(',', ':'))}" for c in reply.tool_calls])


MAX_TOKENS = 16_000


class ClaudeModel:
    def __init__(self, model: str | None = None):
        import anthropic

        self.client = anthropic.Anthropic()
        self.model = model or os.environ.get("CLAUDE_MODEL") or "claude-sonnet-5-5"
        self.usage, self.calls = Usage(), 0

    def create(self, system: str, history: list[Turn], tools: list[Any]) -> Reply:
        message = self.client.messages.create(
            model=self.model,
            max_tokens=MAX_TOKENS,
            cache_control={"type": "ephemeral"},
            system=system,
            tools=[{"name": t.name, "description": t.description, "input_schema": t.schema} for t in tools],
            messages=[self._to_param(turn) for turn in history],
        )
        calls = [ToolCall(b.id, b.name, dict(b.input)) for b in message.content if b.type == "tool_use"]
        text = "".join(b.text for b in message.content if b.type == "text")
        u = message.usage
        usage = Usage(u.input_tokens, u.output_tokens, u.cache_read_input_tokens or 0, u.cache_creation_input_tokens or 0)
        self.usage.add(usage)
        self.calls += 1
        return Reply(text, calls, raw=message.content, stop_reason=message.stop_reason or "end_turn", usage=usage)

    @staticmethod
    def _to_param(turn: Turn) -> dict[str, Any]:
        if turn.role == "assistant":
            return {"role": "assistant", "content": [b.model_dump(exclude_none=True) for b in turn.reply.raw]}
        if turn.results:
            return {"role": "user", "content": [
                {"type": "tool_result", "tool_use_id": r.call_id, "content": r.output, "is_error": r.is_error}
                for r in turn.results]}
        return {"role": "user", "content": turn.text}


class ScriptedModel:

    def __init__(self) -> None:
        self.counter = 0
        self.usage, self.calls = Usage(), 0
        self.per_call: list[Usage] = []

    def create(self, system: str, history: list[Turn], tools: list[Any]) -> Reply:
        reply = self._next(history)
        reply.usage = Usage(estimate_tokens(prompt_text(system, history, tools)), estimate_tokens(reply_text(reply)))
        self.usage.add(reply.usage)
        self.per_call.append(reply.usage)
        self.calls += 1
        return reply

    def _next(self, history: list[Turn]) -> Reply:
        ask = history[0].text
        wants_refund = re.search(r"refund|broken|cracked|damaged", ask, re.IGNORECASE) is not None
        match = re.search(r"\d{3,}", ask)
        done = {c.name: r for t in history if t.reply for c in t.reply.tool_calls
                for u in history for r in u.results if r.call_id == c.id}

        if match is None:
            return Reply("Which order is this about? Please share the order number.", [])
        order_id = int(match.group())

        if "lookup_order" not in done:
            return self._call("lookup_order", {"order_id": order_id})
        lookup = done["lookup_order"].output
        if "not found" in lookup:
            return Reply(f"I couldn't find order {order_id}. Could you check the number?", [])
        if not wants_refund:
            return Reply(f"Here's the latest: {lookup}", [])

        if "get_refund_policy" not in done:
            return self._call("get_refund_policy", {})
        if "issue_refund" not in done:
            total = float(re.search(r"total \$(\d+\.\d{2})", lookup).group(1))
            return self._call("issue_refund", {"order_id": order_id, "amount": total})

        refund = done["issue_refund"]
        if refund.is_error:
            return Reply("I can't issue that refund right now. A person from our team will follow up today.", [])
        return Reply(f"Sorry about that. {refund.output} It reaches your card in 5-7 business days.", [])

    def _call(self, name: str, args: dict[str, Any]) -> Reply:
        self.counter += 1
        return Reply("", [ToolCall(f"toolu_offline_{self.counter}", name, args)])
