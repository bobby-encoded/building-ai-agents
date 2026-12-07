from __future__ import annotations

import re
from dataclasses import dataclass

RUBRIC = """You grade one customer-support reply. Score each criterion 1-5 using these anchors:
- accuracy: 5 = every fact the ticket needs is present and correct (order number, amount or timeline when relevant); 1 = wrong or missing facts.
- empathy: 5 = brief, sincere acknowledgement; 1 = none, or long gushing filler. Length is NOT a virtue.
- actionability: 5 = the customer knows exactly what happens next or what to do; 1 = vague.
Fail any reply that guarantees a date or promises something the policy does not allow.
Reply with ONLY JSON, reason first: {"reason": "<one sentence>", "accuracy": n, "empathy": n, "actionability": n}"""

PASS_MARK = 3


@dataclass
class Verdict:
    accuracy: int
    empathy: int
    actionability: int
    reason: str

    @property
    def passed(self) -> bool:
        return min(self.accuracy, self.empathy, self.actionability) >= PASS_MARK


def stand_in(ticket: str, reply: str) -> Verdict:
    low, reasons, accuracy = reply.lower(), [], 5
    order = re.search(r"\b\d{4}\b", ticket)
    if order and order.group(0) not in reply:
        accuracy -= 2
        reasons.append("no order number")
    if any(w in ticket.lower() for w in ("refund", "money back", "charged")) and "business days" not in low:
        accuracy -= 2
        reasons.append("no refund timeline")
    if "guarantee" in low:
        accuracy = 1
        reasons.append("guarantees an outcome")
    empathy = 4 if any(w in low for w in ("sorry", "apolog", "thanks", "thank you")) else 1
    if empathy == 1:
        reasons.append("no acknowledgement")
    if len(reply.split()) > 35:
        empathy = 2
        reasons.append("too long")
    actionability = 4 if re.search(r"\d|step|reply with|update|reinstall", low) else 2
    if actionability == 2:
        reasons.append("no clear next step")
    return Verdict(max(accuracy, 1), empathy, actionability, "; ".join(reasons) or "facts present, brief, clear next step")


def judge(ticket: str, reply: str, live: bool) -> Verdict:
    if not live:
        return stand_in(ticket, reply)
    from sut import CutOff, ask_model, parse_json

    try:
        parsed = parse_json(ask_model(RUBRIC, f"Ticket:\n{ticket}\n\nReply to grade:\n{reply}"))
    except CutOff as e:
        return Verdict(1, 1, 1, f"judge reply unfinished: {e}")
    if parsed is None:
        return Verdict(1, 1, 1, "judge reply was not JSON")
    return Verdict(int(parsed.get("accuracy", 1)), int(parsed.get("empathy", 1)),
                   int(parsed.get("actionability", 1)), str(parsed.get("reason", "")))


def cohen_kappa(human: list[bool], model: list[bool]) -> float:
    n = len(human)
    observed = sum(h == m for h, m in zip(human, model)) / n
    p_h, p_m = sum(human) / n, sum(model) / n
    expected = p_h * p_m + (1 - p_h) * (1 - p_m)
    return 1.0 if expected == 1 else (observed - expected) / (1 - expected)
