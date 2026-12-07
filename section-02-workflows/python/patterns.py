from __future__ import annotations

import asyncio
import json
import re
from typing import Callable

from llm import FAST, SMART

Log = Callable[[str, str], None]


def unfence(raw: str) -> str:
    return re.sub(r"^```(?:json)?\s*|\s*```$", "", raw.strip())


def gate_facts(raw: str) -> str | None:
    try:
        facts = json.loads(raw)
    except json.JSONDecodeError:
        return "the extractor didn't return JSON"
    return None if facts.get("order_id") else "no order number in the message"


def gate_reply(reply: str, order_id: int) -> str | None:
    words = len(reply.split())
    if words > 80:
        return f"too long ({words} words)"
    if str(order_id) not in reply:
        return "doesn't mention the order number"
    if "guarantee" in reply.lower():
        return "makes a guarantee"
    return None


async def chain(llm, ticket: str, log: Log) -> str:
    raw = await llm.ask("Extract the order number and the issue from the customer message. Reply with JSON only: "
                        '{"order_id": number or null, "issue": "damaged" | "late" | "other"}.', ticket, FAST)
    log("extract", raw)
    raw = unfence(raw)
    problem = gate_facts(raw)
    if problem:
        log("gate 1", f"STOP: {problem}")
        return "Could you share your order number? It's in your confirmation email."
    log("gate 1", "ok")

    facts = json.loads(raw)
    reply = await llm.ask("Draft a short, friendly reply (under 80 words) from these facts. "
                          "Mention the order number. Never guarantee dates.", raw, SMART)
    log("draft", reply)
    problem = gate_reply(reply, facts["order_id"])
    if problem:
        log("gate 2", f"STOP: {problem} -> a person reviews it")
        return "(held for a person to review)"
    log("gate 2", "ok")
    return reply


HANDLERS = {
    "refund": ("You are the refund desk. Be precise about money and timing.", SMART),
    "technical": ("You are the technical desk. Give numbered troubleshooting steps.", SMART),
    "general": ("You are the general desk. Answer briefly.", FAST),
}


async def route(llm, ticket: str, log: Log) -> str:
    label = (await llm.ask("Classify the support ticket. Reply with exactly one word: refund, technical, or general.",
                           ticket, FAST)).strip().lower().strip(".")
    system, tier = HANDLERS.get(label, HANDLERS["general"])
    log("route", f"{label} -> {tier} model")
    reply = await llm.ask(system, ticket, tier)
    log("reply", reply)
    return reply


async def sectioning(llm, ticket: str, log: Log) -> str:
    verdict, answer = await asyncio.gather(
        llm.ask("Is it safe to answer this message automatically? Reply SAFE or UNSAFE only. "
                "UNSAFE if it contains a card number or a password.", ticket, FAST),
        llm.ask("Write a short support reply to the message.", ticket, SMART))
    log("guardrail", verdict)
    final = "Held for a person: the message contains sensitive data." if verdict.startswith("UNSAFE") else answer
    log("final", final)
    return final


async def vote(llm, ticket: str, log: Log, voters: int = 3) -> bool:
    votes = await asyncio.gather(*[
        llm.ask("Is this support ticket urgent (business impact right now)? Answer YES or NO only.", ticket, FAST)
        for _ in range(voters)])
    yes = sum(v.strip().upper().startswith("YES") for v in votes)
    urgent = yes * 2 > voters
    log("votes", ", ".join(v.strip() for v in votes))
    log("decision", f"{'URGENT' if urgent else 'normal queue'} ({yes}/{voters})")
    return urgent


def parse_plan(raw: str, max_tasks: int = 5) -> list[str]:
    text = raw.strip().removeprefix("```json").removeprefix("```").removesuffix("```").strip()
    plan = json.loads(text)
    if not isinstance(plan, list) or not all(isinstance(t, str) for t in plan):
        raise ValueError("plan must be a JSON array of strings")
    return plan[:max_tasks]


async def orchestrate(llm, request: str, log: Log) -> str:
    plan = parse_plan(await llm.ask("Break the request into 2-5 independent writing subtasks. "
                                    "Reply with only a JSON array of strings.", request, SMART))
    log("plan", f"{len(plan)} subtasks")
    parts = await asyncio.gather(*[
        llm.ask(f"You are a technical writer. Do only this subtask: {task}", request, FAST) for task in plan])
    for i, part in enumerate(parts, 1):
        log(f"worker {i}", part)
    final = await llm.ask("Combine these sections into one release-notes document. Keep it tight.",
                          "\n\n---\n\n".join(parts), SMART)
    log("combined", final)
    return final


JUDGE = ("You review support replies. Criteria: apologises, states the refund amount, and says when the money "
         "arrives (5-7 business days). This workflow calls no tools, so fail any reply that says a refund or other "
         "action already happened. Reply PASS, or FAIL: <what to fix>.")


async def evaluate_optimize(llm, ticket: str, log: Log, max_rounds: int = 3) -> tuple[str, bool]:
    prompt, draft = ticket, ""
    for round_no in range(1, max_rounds + 1):
        draft = await llm.ask("Write a short, empathetic support reply. Output only the reply.", prompt, SMART)
        log(f"draft {round_no}", draft)
        verdict = (await llm.ask(JUDGE, draft, FAST)).strip()
        log(f"judge {round_no}", verdict)
        if verdict.upper().startswith("PASS"):
            return draft, True
        prompt = f"Customer: {ticket}\nYour previous draft: {draft}\nFeedback: {verdict}\nRewrite the reply."
    log("cap", f"no PASS after {max_rounds} rounds -> a person reviews it")
    return draft, False
