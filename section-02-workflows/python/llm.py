from __future__ import annotations

import asyncio
import json
import os
import re
from dataclasses import dataclass

FAST, SMART = "fast", "smart"


@dataclass
class Call:
    tier: str
    system: str
    user: str
    reply: str


MAX_TOKENS = 4_000


class ClaudeLlm:
    def __init__(self) -> None:
        import anthropic

        self.client = anthropic.AsyncAnthropic()
        self.models = {SMART: os.environ.get("CLAUDE_MODEL") or "claude-sonnet-5-5",
                       FAST: os.environ.get("CLAUDE_FAST_MODEL") or "claude-haiku-5-5"}
        self.calls: list[Call] = []

    async def ask(self, system: str, user: str, tier: str = SMART) -> str:
        message = await self.client.messages.create(
            model=self.models[tier], max_tokens=MAX_TOKENS, system=system,
            messages=[{"role": "user", "content": user}])
        if message.stop_reason == "max_tokens":
            raise RuntimeError(f"the {tier} model was cut off at max_tokens={MAX_TOKENS}; raise MAX_TOKENS")
        text = "".join(b.text for b in message.content if b.type == "text").strip()
        self.calls.append(Call(tier, system, user, text))
        return text


CLAIMED_ACTION = re.compile(
    r"\b(?:we've|we have|i've|i have|has been|have been|was|were)\s+(?:\w+\s+)?"
    r"(?:refunded|issued|processed|sent|cancell?ed|credited|replaced)\b", re.IGNORECASE)


class OfflineLlm:

    def __init__(self) -> None:
        self.calls: list[Call] = []
        self.votes = 0

    async def ask(self, system: str, user: str, tier: str = SMART) -> str:
        reply = self._answer(system.lower(), user, system)
        self.calls.append(Call(tier, system, user, reply))
        await asyncio.sleep(0)
        return reply

    def _answer(self, s: str, user: str, system: str) -> str:
        u = user.lower()
        if "extract" in s:
            order = re.search(r"\b(\d{4})\b", user)
            issue = ("damaged" if re.search(r"broken|cracked|damaged", u) else
                     "late" if re.search(r"where|late|hasn't arrived|not arrived", u) else "other")
            return json.dumps({"order_id": int(order.group(1)) if order else None, "issue": issue})
        if "classify" in s:
            if re.search(r"charged|refund|money back", u):
                return "refund"
            if re.search(r"crash|error|log in", u):
                return "technical"
            return "general"
        if "safe or unsafe" in s:
            return "UNSAFE" if re.search(r"\d{4} \d{4} \d{4} \d{4}|password", u) else "SAFE"
        if "yes or no" in s:
            self.votes += 1
            urgent = re.search(r"down|asap|losing", u) is not None
            return "NO" if self.votes % 3 == 0 else ("YES" if urgent else "NO")
        if "json array" in s:
            changes = re.search(r"Changes: (.*)$", user).group(1).rstrip(".").split("; ")
            return json.dumps([f"Explain this change for users: {c}" for c in changes])
        if "only this subtask" in s:
            change = system.split("Explain this change for users: ")[1].strip()
            return f"- {change[0].upper()}{change[1:]}."
        if "combine" in s:
            return "What's new in v2.0\n" + user.replace("\n\n---\n\n", "\n")
        if "review support replies" in s:
            if CLAIMED_ACTION.search(user):
                return "FAIL: don't say the refund already happened; no tool call made it. Say a person approves it first."
            missing = [m for m, ok in (("the refund amount", "$" in user),
                                       ("when the money arrives (5-7 business days)", "5-7 business days" in user))
                       if not ok]
            return "PASS" if not missing else "FAIL: add " + " and ".join(missing)
        if "empathetic" in s:
            prev = re.search(r"Your previous draft: (.*)", user)
            feedback = re.search(r"Feedback: (.*)", user)
            prev, feedback = (prev.group(1) if prev else ""), (feedback.group(1) if feedback else "")
            reply = "Sorry your order arrived broken."
            if "$" in prev or "refund amount" in feedback:
                reply += " Once a person on our team approves it, we'll refund the full $64.50."
            if "5-7" in feedback and "$" in prev:
                reply += " It reaches your card in 5-7 business days."
            return reply
        if "draft" in s:
            facts = json.loads(user)
            return (f"Hi, thanks for writing about order {facts['order_id']}. "
                    + {"damaged": "I'm sorry it arrived damaged. I've passed it to our refunds team, who reply within a day.",
                       "late": "It's on its way and should reach you by Friday."}.get(facts["issue"],
                                                                                    "A person from our team will reply today."))
        desk = re.search(r"you are the (\w+) desk", s)
        if desk:
            return f"[{desk.group(1)} desk] " + {
                "refund": "I can see the double charge. One payment will be refunded within 5-7 business days.",
                "technical": "1) Update the app. 2) Sign out and back in. 3) If it still crashes, send us the error text.",
            }.get(desk.group(1), "Yes, we ship to Canada. Delivery takes 5-8 business days.")
        if "support reply" in s:
            return "Thanks for getting in touch. Here's what we can do."
        return "(stand-in has no rule for this prompt)"
