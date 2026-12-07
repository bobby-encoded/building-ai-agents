import asyncio
import sys

from agents import set_tracing_disabled

import claude_agent
import openai_agent
import shop_tools

set_tracing_disabled(True)
quiet = lambda *_: None


def fresh() -> None:
    shop_tools.REFUNDS.clear()


def test_rules_live_in_the_shared_tools() -> None:
    fresh()
    assert shop_tools.issue_refund(2718, 119.0).startswith("Refused")
    assert shop_tools.issue_refund(3141, 10.0).startswith("Refused")
    assert shop_tools.issue_refund(3141, 64.5).startswith("Refunded")
    assert shop_tools.issue_refund(3141, 64.5).startswith("Refused")


def test_openai_sdk_pauses_and_refunds_after_approval() -> None:
    fresh()
    answer = asyncio.run(openai_agent.run(openai_agent.TICKET, approve=True, live=False, log=quiet))
    assert "is on its way" in answer and shop_tools.REFUNDS == ["3141:64.50"], answer


def test_openai_sdk_rejection_means_no_refund() -> None:
    fresh()
    answer = asyncio.run(openai_agent.run(openai_agent.TICKET, approve=False, live=False, log=quiet))
    assert "person" in answer and shop_tools.REFUNDS == [], answer


def test_openai_sdk_only_the_refund_tool_needs_approval() -> None:
    tools = openai_agent.build(live=False).tools
    assert {t.name: t.needs_approval for t in tools} == {"lookup_order": False, "get_refund_policy": False, "issue_refund": True}


def test_the_answer_is_never_a_tools_raw_string() -> None:
    fresh()
    answer = asyncio.run(openai_agent.run(openai_agent.TICKET, approve=True, live=False, log=quiet))
    assert answer == "Your refund of $64.50 for order 3141 is on its way. It reaches your card in 5-7 business days.", answer
    assert shop_tools.next_step("Where is order 9999?", {"lookup_order": shop_tools.lookup_order(9999)}) == \
        "I can't find order 9999. Could you check the number?"
    assert shop_tools.next_step("Where is order 2718?", {"lookup_order": shop_tools.lookup_order(2718)}) == \
        "Order 2718: In transit, expected Friday."


def test_claude_sdk_has_no_builtin_tools_and_a_scoped_subagent() -> None:
    o = claude_agent.options()
    assert o.tools == [] and list(o.agents) == ["refunds"] and claude_agent.REFUND in o.agents["refunds"].tools


def test_claude_sdk_approval_callback() -> None:
    allow = asyncio.run(claude_agent.approve("mcp__shop__lookup_order", {"order_id": 3141}, None))
    deny = asyncio.run(claude_agent.approve("Bash", {"command": "ls"}, None))
    assert allow.behavior == "allow" and deny.behavior == "deny"


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
