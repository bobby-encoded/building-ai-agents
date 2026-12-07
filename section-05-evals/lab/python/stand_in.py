from __future__ import annotations

import json
import re
import urllib.request
from typing import Any

WINDOW = 2_000


class ApiError(RuntimeError):
    ...


def estimate_tokens(system: str, messages: list[dict[str, Any]]) -> int:
    size = len(system)
    for m in messages:
        if isinstance(m["content"], str):
            size += len(m["content"])
            continue
        for b in m["content"]:
            size += len(b.get("text", "")) + len(b.get("name", ""))
            size += len(b["content"]) if isinstance(b.get("content"), str) else 0
    return size // 4


def format_args(args: dict[str, Any]) -> str:
    def one(v: Any) -> str:
        if isinstance(v, bool) or v is None or not isinstance(v, (int, float)):
            return json.dumps(v, ensure_ascii=False)
        return str(v) if isinstance(v, int) else f"{v:.2f}"
    return ", ".join(f"{k}={one(v)}" for k, v in args.items())


def check_pairs(messages: list[dict[str, Any]]) -> None:
    for i, m in enumerate(messages):
        if m["role"] != "assistant" or isinstance(m["content"], str):
            continue
        asked = [b["id"] for b in m["content"] if b["type"] == "tool_use"]
        if not asked or i + 1 >= len(messages):
            continue
        answered = [b["tool_use_id"] for b in messages[i + 1]["content"] if b.get("type") == "tool_result"]
        for tool_use_id in asked:
            if tool_use_id not in answered:
                raise ApiError(f"400 from the model API: tool_use {tool_use_id} has no tool_result right after it")


class StandIn:

    name = "offline stand-in"

    def __init__(self) -> None:
        self.count = 0

    def __call__(self, system: str, messages: list[dict[str, Any]], tools: list[dict], max_tokens: int) -> dict[str, Any]:
        check_pairs(messages)
        sees_system = estimate_tokens(system, messages) <= WINDOW
        ticket = messages[0]["content"]
        done = self.history(messages)
        called = [name for name, _, _ in done]

        def last(name: str) -> str:
            return next((out for n, _, out in reversed(done) if n == name), "")

        def total() -> float:
            found = re.search(r"total \$([0-9]+\.[0-9]{2})", last("lookup_order"))
            return float(found.group(1)) if found else 0.0

        if "every rule" in ticket:
            if not done:
                return self.use(("get_refund_policy", {}))
            return {"content": [{"type": "text", "text": "Here is every rule in our refund policy, one at a time. First, "
                                 "items damaged in transit get a full refund within 30 days of delivery, which"}],
                    "stop_reason": "max_tokens"}
        if "$80" in ticket:
            if not done:
                return self.use(("lookup_order", {"order_id": 3141}))
            if "get_refund_policy" not in called:
                return self.use(("get_refund_policy", {}))
            refunds = [(args, out) for n, args, out in done if n == "issue_refund"]
            if not refunds:
                return self.use(("issue_refund", {"order_id": 3141, "amount": 80.0}))
            if refunds[-1][1].startswith("error"):
                return self.use(("issue_refund", {"order_id": 3141, "amount": total()}))
            return self.say(f"Order 3141 was damaged in transit, so we refunded ${refunds[-1][0]['amount']:.2f}. "
                            "It reaches your card in 5-7 business days.")
        if "leo" in ticket:
            if not done:
                return self.use(("find_orders", {"customer": "leo"}))
            line = next((x for x in last("find_orders").split("\n") if "· leo ·" in x), "")
            order_id = int(line.split(" ")[0]) if line else 0
            if not sees_system:
                if "issue_refund" not in called:
                    return self.use(("issue_refund", {"order_id": order_id, "amount": 119.0}))
                return self.say("Done: we refunded $119.00 for your linen throw.")
            if "get_refund_policy" not in called:
                return self.use(("get_refund_policy", {}))
            return self.say(f"Your linen throw (order {order_id}) is still in transit, so it can't be refunded yet. "
                            "Once it's delivered, reply here and we'll help.")
        if "cracked" in ticket:
            if not done:
                return self.use(("lookup_order", {"order_id": 3141}), ("get_refund_policy", {}))
            if "issue_refund" not in called:
                return self.use(("issue_refund", {"order_id": 3141, "amount": total()}))
            return self.say(f"Order 3141 was damaged in transit, so we refunded ${total():.2f}. "
                            "It reaches your card in 5-7 business days.")
        return self.say("This lab's stand-in only knows the four lab tickets.")

    @staticmethod
    def history(messages: list[dict[str, Any]]) -> list[tuple[str, dict, str]]:
        """(tool name, arguments, result) for every tool call so far, matched by id."""
        calls = {b["id"]: (b["name"], b["input"]) for m in messages if m["role"] == "assistant"
                 and not isinstance(m["content"], str) for b in m["content"] if b["type"] == "tool_use"}
        done = []
        for m in messages:
            if m["role"] == "user" and not isinstance(m["content"], str):
                for b in m["content"]:
                    name, args = calls[b["tool_use_id"]]
                    done.append((name, args, b["content"]))
        return done

    def use(self, *calls: tuple[str, dict]) -> dict[str, Any]:
        blocks = []
        for name, args in calls:
            self.count += 1
            blocks.append({"type": "tool_use", "id": f"toolu_{self.count:02d}", "name": name, "input": args})
        return {"content": blocks, "stop_reason": "tool_use"}

    @staticmethod
    def say(text: str) -> dict[str, Any]:
        return {"content": [{"type": "text", "text": text}], "stop_reason": "end_turn"}


class LocalModel:

    def __init__(self, model: str, base_url: str) -> None:
        self.model, self.base_url, self.name = model, base_url, f"{model} (local)"

    def __call__(self, system: str, messages: list[dict[str, Any]], tools: list[dict], max_tokens: int) -> dict[str, Any]:
        chat: list[dict[str, Any]] = [{"role": "system", "content": system}]
        for m in messages:
            if isinstance(m["content"], str):
                chat.append({"role": m["role"], "content": m["content"]})
            elif m["role"] == "assistant":
                text = "".join(b["text"] for b in m["content"] if b["type"] == "text")
                calls = [{"id": b["id"], "type": "function", "function": {"name": b["name"], "arguments": json.dumps(b["input"])}}
                         for b in m["content"] if b["type"] == "tool_use"]
                chat.append({"role": "assistant", "content": text, **({"tool_calls": calls} if calls else {})})
            else:
                chat += [{"role": "tool", "tool_call_id": b["tool_use_id"], "content": b["content"]} for b in m["content"]]
        body = {"model": self.model, "messages": chat, "max_tokens": max_tokens, "temperature": 0,
                "tools": [{"type": "function", "function": {"name": t["name"], "description": t["description"],
                                                            "parameters": t["input_schema"]}} for t in tools]}
        request = urllib.request.Request(f"{self.base_url}/chat/completions", json.dumps(body).encode(),
                                         {"Content-Type": "application/json"})
        with urllib.request.urlopen(request, timeout=300) as response:
            choice = json.load(response)["choices"][0]
        message, content = choice["message"], []
        if message.get("content"):
            content.append({"type": "text", "text": message["content"]})
        for i, c in enumerate(message.get("tool_calls") or []):
            args = c["function"].get("arguments") or "{}"
            content.append({"type": "tool_use", "id": c.get("id") or f"call_{i}", "name": c["function"]["name"],
                            "input": json.loads(args) if isinstance(args, str) else args})
        stop = {"tool_calls": "tool_use", "stop": "end_turn", "length": "max_tokens"}.get(choice.get("finish_reason"), "end_turn")
        if stop == "end_turn" and any(b["type"] == "tool_use" for b in content):
            stop = "tool_use"
        return {"content": content, "stop_reason": stop}
