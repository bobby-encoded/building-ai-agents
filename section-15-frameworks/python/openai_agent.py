from __future__ import annotations

import asyncio
import json
import os
import sys
from pathlib import Path
from typing import Any

from agents import Agent, Model, ModelResponse, Runner, Usage, function_tool, set_tracing_disabled
from openai.types.responses import ResponseFunctionToolCall, ResponseOutputMessage, ResponseOutputText

import shop_tools

TICKET = "Order 3141 arrived cracked, refund please."


@function_tool
def lookup_order(order_id: int) -> str:
    """Look up one order by its number. Returns the item, the total paid and the delivery status."""
    return shop_tools.lookup_order(order_id)


@function_tool
def get_refund_policy() -> str:
    """Return the refund policy. Read it before promising or issuing any refund."""
    return shop_tools.get_refund_policy()


@function_tool(needs_approval=True)
def issue_refund(order_id: int, amount: float) -> str:
    """Refund an order to the original payment method. Irreversible. Amount must equal the order total."""
    return shop_tools.issue_refund(order_id, amount)


class OfflineModel(Model):

    async def get_response(self, system_instructions, input, model_settings, tools, output_schema, handoffs,
                           tracing, *, previous_response_id=None, conversation_id=None, prompt=None) -> ModelResponse:
        items = [input] if isinstance(input, str) else list(input)
        ticket = next(i["content"] for i in items if isinstance(i, dict) and i.get("role") == "user")
        names = {i.get("call_id"): i.get("name") for i in items if isinstance(i, dict) and i.get("type") == "function_call"}
        done = {names[i["call_id"]]: str(i["output"]) for i in items
                if isinstance(i, dict) and i.get("type") == "function_call_output"}
        step = shop_tools.next_step(ticket, done)
        if isinstance(step, tuple):
            name, args = step
            out = [ResponseFunctionToolCall(type="function_call", id=f"fc_{len(done)}", call_id=f"call_{len(done)}",
                                            name=name, arguments=json.dumps(args))]
        else:
            out = [ResponseOutputMessage(type="message", id=f"msg_{len(done)}", role="assistant", status="completed",
                                         content=[ResponseOutputText(type="output_text", text=step, annotations=[])])]
        return ModelResponse(output=out, usage=Usage(), response_id=None)

    def stream_response(self, *args: Any, **kwargs: Any):
        raise NotImplementedError("the offline stand-in doesn't stream")


def build(live: bool) -> Agent:
    return Agent(name="Ladle & Loom support", instructions=shop_tools.INSTRUCTIONS,
                 tools=[lookup_order, get_refund_policy, issue_refund],
                 model=(os.environ.get("OPENAI_MODEL") or None) if live else OfflineModel())


async def run(ticket: str, approve: bool, live: bool, log=print) -> str:
    agent = build(live)
    decisions: dict[str, str] = {}
    result = await Runner.run(agent, ticket)
    while result.interruptions:
        state = result.to_state()
        for item in result.interruptions:
            decisions[item.raw_item.call_id] = "approved" if approve else "rejected"
            state.approve(item) if approve else state.reject(item)
        result = await Runner.run(agent, state)
    outputs = {i["call_id"]: i["output"] for i in result.to_input_list() if i.get("type") == "function_call_output"}
    seen: set[str] = set()
    for item in result.to_input_list():
        if item.get("type") != "function_call" or item["call_id"] in seen:
            continue
        seen.add(item["call_id"])
        if item["call_id"] in decisions:
            log(f"  approval  {item['name']} -> {decisions[item['call_id']]} by a person")
        log(f"  tool      {item['name']}({json.loads(item['arguments'])}) -> {outputs.get(item['call_id'], '')}")
    return str(result.final_output)


def load_dotenv(path: Path) -> None:
    if path.exists():
        for line in path.read_text().splitlines():
            key, _, value = line.strip().partition("=")
            if value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


def main() -> None:
    load_dotenv(Path(__file__).resolve().parents[2] / ".env")
    live = "--live" in sys.argv
    if live and not os.environ.get("OPENAI_API_KEY"):
        print("✗ --live needs OPENAI_API_KEY (put it in .env at the repo root)")
        sys.exit(1)
    if not live:
        set_tracing_disabled(True)
    print(f"OpenAI Agents SDK · {'live' if live else 'offline stand-in model'}\n  ticket    {TICKET}")
    print(f"  answer    {asyncio.run(run(TICKET, approve='--reject' not in sys.argv, live=live))}")
    print(f"  refunds   {shop_tools.REFUNDS or 'none'}")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
