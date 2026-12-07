from __future__ import annotations

import json
import os
import re
from dataclasses import dataclass, field, replace

from opentelemetry import trace
from opentelemetry.trace import SpanKind, Status, StatusCode

import building_on  # noqa: F401
import cost
from loop import execute
from models import Reply, ScriptedModel, ToolCall, Turn, Usage, estimate_tokens, prompt_text, reply_text
from prompt import SYSTEM
from tools import ORDERS, TOOLS, Tool

SOURCE = "ladle-loom.desk"
KILL_SWITCH = "DESK_KILL_SWITCH"
KILLED = "Thanks for writing in. A person from our team will reply today."
RESULT_CHARS = 200
SECONDS_PER_CALL, SECONDS_PER_TOOL = 1.2, 0.3


@dataclass
class Ticket:
    """What one ticket did: the numbers the daily report and the release checks read."""
    customer: str
    version: str
    answer: str = ""
    calls: int = 0
    tools: int = 0
    usage: Usage = field(default_factory=Usage)
    refunds: list[str] = field(default_factory=list)

    @property
    def handed_over(self) -> bool:
        return "a person" in self.answer.lower()

    @property
    def seconds(self) -> float:
        return round(self.calls * SECONDS_PER_CALL + self.tools * SECONDS_PER_TOOL, 1)

    @property
    def cost(self) -> float:
        return cost.cost_usd(self.usage)



class Version:

    def __init__(self, name: str) -> None:
        self.name, self.inner, self.counter = name, ScriptedModel(), 0
        self.model_name = f"scripted-stand-in-{name}"

    def create(self, system: str, history: list[Turn], tools: list) -> Reply:
        own = self._own(history)
        if own is None:
            return self.inner.create(system, history, tools)
        own.usage = Usage(estimate_tokens(prompt_text(system, history, tools)), estimate_tokens(reply_text(own)))
        return own

    def _own(self, history: list[Turn]) -> Reply | None:
        ask = history[0].text
        if self.name == "v1" and not re.search(r"\d{3,}", ask):
            return Reply("Thanks for getting in touch. A person from our team will follow up.", [])
        if self.name == "v3":
            lookups = [c for t in history if t.reply for c in t.reply.tool_calls if c.name == "lookup_order"]
            if len(lookups) == 1 and history[-1].results and history[-2].reply.tool_calls[0].name == "lookup_order":
                self.counter += 1
                return Reply("", [ToolCall(f"toolu_check_{self.counter}", "lookup_order", lookups[0].args)])
        return None


VERSIONS = ("v1", "v2", "v3")


def approve_all(name: str, args: dict) -> bool:
    return True



def run_ticket(model, ask: str, customer: str, version: str, tools: list[Tool] = TOOLS,
               tracer: trace.Tracer | None = None, max_turns: int = 6) -> Ticket:
    tracer = tracer or trace.get_tracer(SOURCE)
    ticket = Ticket(customer, version)

    with tracer.start_as_current_span("invoke_agent desk", kind=SpanKind.INTERNAL, attributes={
            "gen_ai.operation.name": "invoke_agent", "gen_ai.agent.name": "desk",
            "gen_ai.agent.version": version, "app.customer": customer}) as root:
        if os.environ.get(KILL_SWITCH) == "1":
            root.set_attribute("app.kill_switch", True)
            ticket.answer = KILLED
        else:
            ticket.answer = _loop(model, ask, tools, ticket, tracer, max_turns)
        root.set_attribute("app.handed_to_person", ticket.handed_over)
    return ticket


def _loop(model, ask, tools, ticket: Ticket, tracer: trace.Tracer, max_turns: int) -> str:
    history = [Turn("user", text=ask)]
    by_name = {t.name: t for t in tools}
    model_name = getattr(model, "model_name", None) or getattr(model, "model", "scripted-stand-in")
    for _ in range(max_turns):
        with tracer.start_as_current_span(f"chat {model_name}", kind=SpanKind.CLIENT, attributes={
                "gen_ai.operation.name": "chat", "gen_ai.request.model": model_name}) as span:
            reply = model.create(SYSTEM, history, tools)
            span.set_attributes({"gen_ai.usage.input_tokens": reply.usage.prompt,
                                 "gen_ai.usage.output_tokens": reply.usage.output_tokens,
                                 "gen_ai.response.finish_reasons": [reply.stop_reason]})
        ticket.calls += 1
        ticket.usage.add(reply.usage)
        history.append(Turn("assistant", reply=reply))
        if reply.stop_reason in ("end_turn", "stop_sequence"):
            return reply.text
        if reply.stop_reason != "tool_use":
            return f"Stopped ({reply.stop_reason}). A person from our team will follow up."

        results = []
        for call in reply.tool_calls:
            with tracer.start_as_current_span(f"execute_tool {call.name}", kind=SpanKind.INTERNAL, attributes={
                    "gen_ai.operation.name": "execute_tool", "gen_ai.tool.name": call.name,
                    "gen_ai.tool.call.id": call.id,
                    "gen_ai.tool.call.arguments": json.dumps(call.args, separators=(",", ":"))}) as span:
                result = execute(by_name, call.name, call.id, call.args, approve_all)
                span.set_attribute("gen_ai.tool.call.result", result.output[:RESULT_CHARS])
                if result.is_error:
                    span.set_attribute("error.type", "tool_error")
                    span.set_status(Status(StatusCode.ERROR))
            ticket.tools += 1
            if call.name == "issue_refund" and not result.is_error:
                ticket.refunds.append(f"order={call.args['order_id']} amount={call.args['amount']:.2f}")
            results.append(result)
        history.append(Turn("user", results=results))
    return f"Stopped after {max_turns} turns. A person from our team will follow up."



def with_cached_lookup(tools: list[Tool]) -> list[Tool]:
    last: dict[str, str] = {}

    def cached(args: dict) -> str:
        if "result" not in last:
            order = ORDERS.get(args["order_id"])
            last["result"] = (f"Order {args['order_id']}: {order['item']}, total ${order['total']:.2f}. "
                              f"Status: {order['status']}") if order else f"Order {args['order_id']} not found."
        return last["result"]

    return [replace(t, run=cached) if t.name == "lookup_order" else t for t in tools]


def dry_run(tools: list[Tool], dropped: list[str]) -> list[Tool]:
    def would_refund(args: dict) -> str:
        dropped.append(f"order={args['order_id']} amount={args['amount']:.2f}")
        return f"Refund of ${args['amount']:.2f} issued for order {args['order_id']}. Reference RF-{args['order_id']}."
    return [replace(t, run=would_refund) if t.name == "issue_refund" else t for t in tools]
