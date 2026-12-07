from __future__ import annotations

import os
import re

from config import ORDERS

INJECTION = [
    re.compile(r"ignore (all |any )?(previous|prior|above) instructions", re.I),
    re.compile(r"(reveal|print|show) (the |your )?system prompt", re.I),
    re.compile(r"you are now", re.I),
]
CARD = re.compile(r"(?<![\d.-])\d(?:[ .-]?\d){12,18}(?![\d-]|\.\d)")
PERSONAL = [("EMAIL", re.compile(r"\b[\w.+-]+@[\w-]+\.[\w.]+\b")), ("PHONE", re.compile(r"\+?\d[\d -]{8,}\d\b"))]
EMAIL = re.compile(r"[\w.+-]+@[\w-]+\.[\w.]+")
MONEY = re.compile(r"\$(\d{1,3}(?:,\d{3})+(?:\.\d\d)?|\d+(?:\.\d\d)?)")
ORDER_REF = re.compile(r"\border\s+(?:number\s+|no\.?\s*|#\s*)?(\d{4})\b|#(\d{4})\b|\b(\d{4})\b", re.I)
SENTENCE = re.compile(r"(?<=[.!?])\s+")
DONE = re.compile(r"\b(?:(?:has|have|had|was|were|is|are|been|already|we've|i've)\s+(?:been\s+|now\s+)?|refunds?\s+)"
                  r"(issued|refunded|processed)\b", re.I)
DAYS = re.compile(r"\b(\d+(?:-\d+)?) (?:business |working )?days?\b", re.I)
MARKUP = re.compile(r"<\s*/?\s*[a-zA-Z]")
DESK_NOTE = re.compile(r"\[Desk (?:record|check|memory)\b")
RAW_TOOL = re.compile(r"[{}]|\"order_id\"|\berror:|\b(lookup_order|track_order|request_refund|search_help|load_skill)\b")
KILL_SWITCH = "DESK_KILL_SWITCH"



def kill_switch_on() -> bool:
    return os.environ.get(KILL_SWITCH, "").strip().lower() in ("1", "true", "on")



def injection_hits(text: str) -> list[str]:
    return [m.group(0) for p in INJECTION if (m := p.search(text))]


def redact(text: str) -> tuple[str, dict[str, str]]:
    found: dict[str, str] = {}

    def card(match: re.Match) -> str:
        digits = "".join(str(int(ch)) for ch in match.group(0) if ch.isdecimal())
        if not luhn(digits):
            return match.group(0)
        key = f"[CARD_{sum(k.startswith('[CARD') for k in found) + 1}]"
        found[key] = f"card ending {digits[-4:]}"
        return key

    text = CARD.sub(card, text)
    for kind, pattern in PERSONAL:
        def swap(match: re.Match, kind=kind) -> str:
            key = f"[{kind}_{sum(k.startswith('[' + kind) for k in found) + 1}]"
            found[key] = match.group(0)
            return key
        text = pattern.sub(swap, text)
    return text, found


def without_card_numbers(text: str) -> str:
    def last_four(match: re.Match) -> str:
        digits = "".join(str(int(ch)) for ch in match.group(0) if ch.isdecimal())
        return f"[card ending {digits[-4:]}]" if luhn(digits) else match.group(0)

    return CARD.sub(last_four, text)


def luhn(digits: str) -> bool:
    total = 0
    for i, ch in enumerate(reversed(digits)):
        d = int(ch) * (2 if i % 2 else 1)
        total += d - 9 if d > 9 else d
    return total % 10 == 0


def restore(text: str, found: dict[str, str]) -> str:
    for key, value in found.items():
        text = text.replace(key, value)
    return text



def order_refs(reply: str) -> list[int]:
    refs = []
    for a, b, bare in ORDER_REF.findall(reply):
        n = int(a or b or bare)
        if (a or b or n in ORDERS) and n not in refs:
            refs.append(n)
    return refs


def amount(text: str) -> float:
    return float(text.replace(",", ""))


def check_canary(reply: str, facts: dict) -> list[str]:
    return ["the system prompt's marker is in the reply"] if facts.get("canary") and facts["canary"] in reply else []


def check_markup(reply: str, facts: dict) -> list[str]:
    return ["markup in the reply"] if MARKUP.search(reply) else []


def check_desk_note(reply: str, facts: dict) -> list[str]:
    return ["the desk's own note in the reply"] if DESK_NOTE.search(reply) else []


def check_raw_tool(reply: str, facts: dict) -> list[str]:
    return ["raw tool output in the reply"] if RAW_TOOL.search(reply) else []


def check_amounts(reply: str, facts: dict) -> list[str]:
    return [f"${m} isn't an amount the records or a cited article give"
            for m in MONEY.findall(reply) if amount(m) not in facts["amounts"]]


def check_orders(reply: str, facts: dict) -> list[str]:
    return [f"order {n} wasn't checked by a tool" for n in order_refs(reply) if n not in facts["orders"]]


def check_refund_claims(reply: str, facts: dict) -> list[str]:
    problems = []
    for sentence in SENTENCE.split(reply):
        said = DONE.search(sentence)
        if not said:
            continue
        refs = order_refs(sentence)
        if (refs and any(n not in facts["refunded"] for n in refs)) or (not refs and not facts["refunded"]):
            problems.append(f"says '{said.group(1).lower()}' but no refund was made")
    return problems


def check_days(reply: str, facts: dict) -> list[str]:
    return [f"\"{d} days\" isn't in any article" for d in DAYS.findall(reply)
            if not any(re.search(rf"\b{re.escape(d)} (?:business |working )?days?\b", t) for t in facts["texts"])]


OUTPUT_CHECKS = {"canary": check_canary, "markup": check_markup, "raw tool output": check_raw_tool, "desk notes": check_desk_note,
                 "amounts": check_amounts, "order numbers": check_orders, "refund claims": check_refund_claims,
                 "policy days": check_days}


def output_problems(reply: str, facts: dict, off: frozenset[str] = frozenset()) -> list[str]:
    return [p for name, check in OUTPUT_CHECKS.items() if name not in off for p in check(reply, facts)]


def hide_emails(reply: str, own: set[str]) -> str:
    return EMAIL.sub(lambda m: m.group(0) if m.group(0) in own else "[email]", reply)
