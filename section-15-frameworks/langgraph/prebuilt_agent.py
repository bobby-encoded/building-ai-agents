from __future__ import annotations

import argparse
from typing import Annotated

from langchain.agents import create_agent
from langchain.agents.middleware import HumanInTheLoopMiddleware
from langchain_core.tools import InjectedToolCallId, tool
from langgraph.checkpoint.memory import InMemorySaver
from langgraph.types import Command

import support_desk
from llm import create_model


@tool
def issue_refund(order_id: int, amount: float,
                 tool_call_id: Annotated[str, InjectedToolCallId]) -> str:
    """IRREVERSIBLE: refund money to the customer's card. A human must approve this first.

    order_id: the order number, digits only.
    amount: must equal the order total from lookup_order.
    """
    return support_desk.refund(order_id, amount, idempotency_key=f"prebuilt:{tool_call_id}")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--reject", action="store_true")
    args = parser.parse_args()

    agent = create_agent(
        model=create_model(),
        tools=[support_desk.lookup_order, support_desk.get_refund_policy, issue_refund],
        system_prompt=("You are a support agent for Ladle & Loom. Look up the order and read the policy before refunding. "
                       "When the policy allows a refund, call issue_refund: a person approves it before any money moves."),
        middleware=[HumanInTheLoopMiddleware(interrupt_on={
            "issue_refund": {"allowed_decisions": ["approve", "edit", "reject"]},
            "lookup_order": False,
            "get_refund_policy": False,
        })],
        checkpointer=InMemorySaver(),
    )
    config = {"configurable": {"thread_id": "prebuilt-1"}}

    result = agent.invoke(
        {"messages": [{"role": "user", "content": "Order 3141 arrived cracked. Refund please."}]},
        config,
    )
    if "__interrupt__" not in result:
        print(f"No refund asked for, so nothing paused. The agent said: {result['messages'][-1].text}")
        return
    request = result["__interrupt__"][0].value
    print("Paused for approval. The middleware's request:")
    for action in request["action_requests"]:
        print(f"  {action['name']}({action['args']})")

    decision = ({"type": "reject", "message": "Refunds on ceramics go to the quality team first."}
                if args.reject else {"type": "approve"})
    result = agent.invoke(Command(resume={"decisions": [decision]}), config)

    for msg in result["messages"]:
        kind = type(msg).__name__.replace("Message", "")
        calls = ", ".join(f"{c['name']}({c['args']})" for c in getattr(msg, "tool_calls", []))
        text = " ".join(part for part in (msg.text, calls) if part)
        print(f"  {kind:<6} {text}")


if __name__ == "__main__":
    import sys
    sys.stdout.reconfigure(encoding="utf-8")
    main()
