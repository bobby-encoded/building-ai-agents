from __future__ import annotations

import json
import re
import time

from models import ModelUnavailable

ROUTES = {"articles": "Searching the help articles", "agent": "Working on your request"}
TOOLS = {
    "lookup_order": "Looking up your order",
    "track_order": "Checking where your parcel is",
    "request_refund": "Asking a person to approve the refund",
    "search_help": "Searching the help articles",
    "load_skill": "Reading the desk's notes on this",
    "hand_off": "Passing this to a person",
}


def progress(event: dict) -> str | None:
    if event.get("type") == "route":
        return ROUTES.get(event.get("route", ""))
    if event.get("type") == "tool":
        return TOOLS.get(event.get("tool", ""))
    if event.get("type") == "escalate":
        return "Checking the reply once more"
    return None


def sse(event: str, data: dict) -> str:
    return f"event: {event}\ndata: {json.dumps(data, separators=(',', ':'), ensure_ascii=False)}\n\n"


def sentences(reply: str) -> list[str]:
    return [s for s in re.split(r"(?<=[.!?])\s+", reply.strip()) if s]


class CircuitBreaker:

    def __init__(self, threshold: int = 3, cooldown: float = 30.0, clock=time.monotonic) -> None:
        self.threshold, self.cooldown, self.clock = threshold, cooldown, clock
        self.state, self.failures, self.opened_at = "closed", 0, 0.0

    def allow(self) -> bool:
        if self.state == "open" and self.clock() - self.opened_at >= self.cooldown:
            self.state = "half-open"
        return self.state != "open"

    def succeeded(self) -> None:
        self.state, self.failures = "closed", 0

    def failed(self) -> None:
        self.failures += 1
        if self.state == "half-open" or self.failures >= self.threshold:
            self.state, self.opened_at = "open", self.clock()


class Fallback:

    def __init__(self, primary, backup, breaker: CircuitBreaker) -> None:
        self.primary, self.backup, self.breaker = primary, backup, breaker
        self.name, self.real = primary.name, primary.real

    def next(self, system: str, messages: list[dict], tools: list):
        if self.breaker.allow():
            try:
                step = self.primary.next(system, messages, tools)
            except ModelUnavailable:
                self.breaker.failed()
                if self.backup is None:
                    raise
            else:
                self.breaker.succeeded()
                return step
        if self.backup is None:
            raise ModelUnavailable("circuit open")
        return self.backup.next(system, messages, tools)
