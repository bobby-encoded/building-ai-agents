from __future__ import annotations

import os
import re
from pathlib import Path
from typing import Any

from langchain_core.language_models.chat_models import BaseChatModel
from langchain_core.messages import AIMessage, BaseMessage, HumanMessage, ToolMessage
from langchain_core.outputs import ChatGeneration, ChatResult


def load_dotenv(path: Path = Path(__file__).resolve().parents[2] / ".env") -> None:
    if path.exists():
        for line in path.read_text().splitlines():
            key, _, value = line.strip().partition("=")
            if value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


load_dotenv()


class OfflineSupportModel(BaseChatModel):

    @property
    def _llm_type(self) -> str:
        return "offline-support-script"

    def bind_tools(self, tools: Any, **kwargs: Any) -> "OfflineSupportModel":
        return self

    def _generate(self, messages: list[BaseMessage], stop: Any = None,
                  run_manager: Any = None, **kwargs: Any) -> ChatResult:
        return ChatResult(generations=[ChatGeneration(message=self._next(messages))])

    def _next(self, messages: list[BaseMessage]) -> AIMessage:
        ticket = next((m.content for m in messages if isinstance(m, HumanMessage)), "")
        results = {m.name: str(m.content) for m in messages if isinstance(m, ToolMessage)}
        turn = sum(1 for m in messages if isinstance(m, AIMessage))
        match = re.search(r"\b(\d{4})\b", str(ticket))
        order_id = int(match.group(1)) if match else 0

        if "lookup_order" not in results:
            return self._call("lookup_order", {"order_id": order_id}, turn)
        if "No order" in results["lookup_order"]:
            return AIMessage(content="I couldn't find that order. Could you check the 4-digit order number?")
        if "get_refund_policy" not in results:
            return self._call("get_refund_policy", {}, turn)
        if "issue_refund" not in results:
            if "damage" not in results["lookup_order"].lower():
                return AIMessage(content="This order isn't eligible for a refund under our policy.")
            return self._call("issue_refund", {"order_id": order_id, "amount": _total(results)}, turn)
        refund = results["issue_refund"]
        if "Refunded" in refund or "already issued" in refund:
            return AIMessage(content=f"(offline reply) Your refund of ${_total(results):.2f} for order {order_id} is on its way. "
                                     "It reaches your card in 5-7 business days.")
        if "already refunded" in refund:
            return AIMessage(content=f"(offline reply) Order {order_id} is already refunded: ${_total(results):.2f} goes back to "
                                     "your card within 5-7 business days of that refund. Nothing more is charged or refunded.")
        return AIMessage(content="(offline reply) I can't refund this one myself. A person will follow up within a day.")

    @staticmethod
    def _call(name: str, args: dict, turn: int) -> AIMessage:
        return AIMessage(content="", tool_calls=[{"name": name, "args": args, "id": f"call_{turn}_{name}"}])


def _total(results: dict[str, str]) -> float:
    return float(re.search(r"\$(\d+\.\d{2})", results["lookup_order"]).group(1))


def create_model() -> BaseChatModel:
    if os.environ.get("ANTHROPIC_API_KEY") and os.environ.get("LANGGRAPH_OFFLINE") != "1":
        from langchain_anthropic import ChatAnthropic

        return ChatAnthropic(model=os.environ.get("CLAUDE_MODEL") or "claude-sonnet-5-5", max_tokens=16_000)
    return OfflineSupportModel()


def provider_name() -> str:
    live = os.environ.get("ANTHROPIC_API_KEY") and os.environ.get("LANGGRAPH_OFFLINE") != "1"
    return "anthropic (live)" if live else "offline (scripted test double)"
