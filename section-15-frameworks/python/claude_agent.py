from __future__ import annotations

import asyncio
import os
import sys
from pathlib import Path

from claude_agent_sdk import (AgentDefinition, AssistantMessage, ClaudeAgentOptions, ClaudeSDKClient,
                              PermissionResultAllow, PermissionResultDeny, ResultMessage, TextBlock, ToolUseBlock,
                              create_sdk_mcp_server, tool)

import shop_tools
from openai_agent import load_dotenv


def text(value: str) -> dict:
    return {"content": [{"type": "text", "text": value}]}


@tool("lookup_order", "Look up one order by its number. Returns the item, total and delivery status.", {"order_id": int})
async def lookup_order(args: dict) -> dict:
    return text(shop_tools.lookup_order(int(args["order_id"])))


@tool("get_refund_policy", "Return the refund policy. Read it before promising or issuing any refund.", {})
async def get_refund_policy(args: dict) -> dict:
    return text(shop_tools.get_refund_policy())


@tool("issue_refund", "Refund an order. Irreversible; a person approves it. Amount must equal the order total.",
      {"order_id": int, "amount": float})
async def issue_refund(args: dict) -> dict:
    return text(shop_tools.issue_refund(int(args["order_id"]), float(args["amount"])))


SHOP = create_sdk_mcp_server("shop", tools=[lookup_order, get_refund_policy, issue_refund])
READ = ["mcp__shop__lookup_order", "mcp__shop__get_refund_policy"]
REFUND = "mcp__shop__issue_refund"


async def approve(tool_name: str, tool_input: dict, context) -> PermissionResultAllow | PermissionResultDeny:
    if tool_name in READ:
        return PermissionResultAllow()
    if tool_name == REFUND:
        auto = os.environ.get("AUTO_APPROVE") == "1" or not sys.stdin.isatty()
        ok = auto or input(f"  Approve refund {tool_input}? [y/N] ").strip().lower() == "y"
        return PermissionResultAllow() if ok else PermissionResultDeny(message="A person rejected this refund. Don't retry.")
    return PermissionResultDeny(message=f"{tool_name} isn't allowed for this agent.")


def options() -> ClaudeAgentOptions:
    return ClaudeAgentOptions(
        system_prompt=shop_tools.INSTRUCTIONS + " Delegate refunds to the refunds agent.",
        model=os.environ.get("CLAUDE_MODEL") or "claude-sonnet-5-5",
        mcp_servers={"shop": SHOP},
        strict_mcp_config=True,
        setting_sources=[],
        tools=[],
        can_use_tool=approve,
        agents={"refunds": AgentDefinition(
            description="Handles refund requests for damaged orders: checks the order and policy, then issues the refund.",
            prompt="You handle refunds. Look up the order, read the policy, and refund only damaged orders, for the exact total.",
            tools=[*READ, REFUND],
            model="haiku")},
        max_turns=8,
    )


async def run(ticket: str) -> None:
    async with ClaudeSDKClient(options=options()) as client:
        await client.query(ticket)
        async for message in client.receive_response():
            if isinstance(message, AssistantMessage):
                who = "refunds agent" if message.parent_tool_use_id else "agent"
                for block in message.content:
                    if isinstance(block, ToolUseBlock):
                        print(f"  {who:<14} tool {block.name} {block.input}")
                    elif isinstance(block, TextBlock) and block.text.strip():
                        print(f"  {who:<14} {block.text.strip()}")
            elif isinstance(message, ResultMessage):
                cost = f"${message.total_cost_usd:.4f}" if message.total_cost_usd is not None else "n/a"
                print(f"  done           cost {cost}, refunds {shop_tools.REFUNDS or 'none'}")


def main() -> None:
    if "--check" in sys.argv:
        o = options()
        print(f"model {o.model} · MCP servers {list(o.mcp_servers)} · built-in tools {o.tools} · "
              f"sub-agents {list(o.agents)} (tools {o.agents['refunds'].tools}) · approval callback set: {o.can_use_tool is approve}")
        return
    load_dotenv(Path(__file__).resolve().parents[2] / ".env")
    words = [a for a in sys.argv[1:] if not a.startswith("--")]
    asyncio.run(run(" ".join(words) or "Order 3141 arrived cracked, refund please."))


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
