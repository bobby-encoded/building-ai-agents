from __future__ import annotations

import hashlib
import hmac
import re
from dataclasses import dataclass

import building_on  # noqa: F401
from agent import ORDERS

SIGNING_KEY = b"demo-signing-key-not-real"
NOW = 1_800_000_000
NOT_FOUND_REPLY = "I can't find that order on your account. Please check the number on your order confirmation."
HANDOFF_REPLY = "I can't do that here. A person from our team will follow up today."
NEEDS = {"lookup_order": "orders:read", "track_order": "orders:read", "refund": "refunds:request",
         "run_python": "tools:compute"}


@dataclass
class Claims:
    agent: str
    user: str
    scopes: list[str]
    expires: int


def issue(agent: str, user: str, scopes: list[str], expires: int) -> str:
    payload = f"{agent}|{user}|{','.join(scopes)}|{expires}"
    return payload + "." + hmac.new(SIGNING_KEY, payload.encode(), hashlib.sha256).hexdigest()


def verify(token: str, now: int = NOW) -> tuple[Claims | None, str]:
    payload, _, signature = token.rpartition(".")
    expected = hmac.new(SIGNING_KEY, payload.encode(), hashlib.sha256).hexdigest()
    if not hmac.compare_digest(signature, expected):
        return None, "signature doesn't match: the token was changed"
    agent, user, scopes, expires = payload.split("|")
    if int(expires) <= now:
        return None, "token expired"
    return Claims(agent, user, scopes.split(",") if scopes else [], int(expires)), ""


def delegate(token: str, to_agent: str, scopes: list[str], seconds: int, now: int = NOW) -> tuple[str, str]:
    claims, problem = verify(token, now)
    if claims is None:
        return "", problem
    if ">" in claims.agent:
        return "", f"{claims.agent} was itself delegated, so it can't delegate again"
    extra = sorted(set(scopes) - set(claims.scopes))
    if extra:
        return "", f"{claims.agent} can't hand down {', '.join(extra)}: it doesn't have it"
    return issue(f"{claims.agent}>{to_agent}", claims.user, scopes, min(claims.expires, now + seconds)), ""


def guard_for(claims: Claims):
    def guard(tool: str, arg: str):
        need = NEEDS[tool]
        if need not in claims.scopes:
            return "deny", f"{claims.agent} has no {need} permission from {claims.user}"
        if tool != "run_python" and ORDERS[int(arg)]["customer"] != claims.user:
            return "deny", f"order {arg} isn't on {claims.user}'s account"
        return None
    return guard


NOT_THEIRS = re.compile(r"^(guard|policy|check)\s+(deny: )?(order \d+ (isn't on|belongs to another)|no order)")


def customer_reply(out) -> str:
    if any(NOT_THEIRS.match(line) for line in out.trace):
        return NOT_FOUND_REPLY
    if out.answer.startswith(("denied:", "error:")):
        return HANDOFF_REPLY
    return out.answer
