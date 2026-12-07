from __future__ import annotations

import re

REFUND = re.compile(r"\b(?:refund|money back|cracked|broken|damaged|chipped|smashed)\b", re.I)
REFUND_TOOLS = ("lookup_order", "request_refund", "search_help")


def pick(conversation: list[str]) -> str:
    return "refunds" if any(REFUND.search(said) for said in conversation) else "general"


def tools_for(agent: str, tools: list[str]) -> list[str]:
    if agent == "refunds":
        return [t for t in tools if t in REFUND_TOOLS]
    return [t for t in tools if t != "request_refund"]


def prompt_for(agent: str, base: str) -> str:
    if agent == "refunds":
        return (f"{base}\n\nYou are the refunds specialist. Look the order up, check it arrived damaged, and ask for "
                "the refund. Anything else goes to a person.")
    return (f"{base}\n\nYou answer questions about orders, delivery and the shop's policies. You can't refund: if the "
            "customer wants a refund, hand the ticket off and say a person will follow up.")
