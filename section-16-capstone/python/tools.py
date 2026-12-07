from __future__ import annotations

import json
import re
import threading
from collections.abc import Callable
from dataclasses import dataclass, field

from opentelemetry import trace
from opentelemetry.trace import NoOpTracer

import telemetry
from config import ORDERS
from knowledge import Library
from store import PAY_TIMEOUT, Store

TOOL_TIMEOUT = 10.0
NOT_FOUND = "No order {n} on this customer's account."


@dataclass(frozen=True)
class ToolSpec:
    name: str
    description: str
    param: str
    kind: str
    about: str


SPECS = [
    ToolSpec("lookup_order", "Look up one of the signed-in customer's orders: item, total, status, and where any refund "
             "for it stands.",
             "order_id", "integer", "The 4-digit order number."),
    ToolSpec("track_order", "Where one of the signed-in customer's orders is now, with any note from the carrier.",
             "order_id", "integer", "The 4-digit order number."),
    ToolSpec("request_refund", "Ask for a refund of an order that arrived damaged. Look the order up first. The "
             "amount is always the order total. It never pays by itself: a person approves.", "order_id", "integer",
             "The 4-digit order number."),
    ToolSpec("search_help", "Search the shop's help articles. Returns the best sections with their citation keys.",
             "query", "string", "The customer's question, in a few words."),
    ToolSpec("load_skill", "Load the support team's guidance: linen-care (washing, drying, stains) or shipping-delays "
             "(late or lost parcels).", "name", "string", "linen-care or shipping-delays"),
    ToolSpec("hand_off", "Hand the ticket to a person when the tools can't answer it. Then tell the customer a person "
             "will follow up today.", "reason", "string", "A few words on why."),
]
SPEC_CHARS = sum(len(s.name) + len(s.description) + len(s.param) + len(s.about) for s in SPECS)


def dumps(value) -> str:
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False)


def money(amount: float) -> str:
    return f"{amount:.2f}"


def call_with_timeout(work: Callable[[], dict], timeout: float = TOOL_TIMEOUT) -> tuple[dict | None, str]:
    box: dict = {}

    def run() -> None:
        try:
            box["result"] = work()
        except Exception:
            box["failed"] = "raised an error"

    thread = threading.Thread(target=run, daemon=True)
    thread.start()
    thread.join(timeout)
    if thread.is_alive():
        return None, f"timed out after {timeout:g}s"
    return box.get("result"), box.get("failed", "")


class CarrierDown(Exception):
    ...


@dataclass
class Toolbox:
    store: Store
    library: Library
    customer: str
    run_id: int
    agent: dict
    now: int
    pay: Callable[[int, float, str], None]
    events: list[dict] = field(default_factory=list)
    amounts: set[float] = field(default_factory=set)
    orders: set[int] = field(default_factory=set)
    refunded: set[int] = field(default_factory=set)
    texts: list[str] = field(default_factory=list)
    keys: list[str] = field(default_factory=list)
    status: str = "answered"
    proposed: dict | None = None
    handoff: str = ""
    unavailable: bool = False
    looked: set[int] = field(default_factory=set)
    tracer: trace.Tracer = field(default_factory=NoOpTracer)
    pay_timeout: float = PAY_TIMEOUT

    @property
    def allowed(self) -> list[str]:
        return [*self.agent["tools"], "hand_off"]

    def call(self, name: str, args: dict, call_id: str = "") -> tuple[str, bool]:
        with telemetry.tool(self.tracer, name, call_id, args) as span:
            event = {"type": "tool", "tool": name, "args": args}
            self.events.append(event)
            result, is_error = self.checked(name, args, event)
            telemetry.tool_done(span, result, event)
            return result, is_error

    def checked(self, name: str, args: dict, event: dict) -> tuple[str, bool]:
        if name not in self.allowed:
            return self.refuse(event, "allowlist", f"{name} isn't one of this desk's tools")
        if name in ("lookup_order", "track_order", "request_refund"):
            n = order_number(args.get("order_id"))
            if n is None:
                return self.refuse(event, "arguments", "order_id must be a 4-digit number")
            self.orders.add(n)
            order = ORDERS.get(n)
            if order is None or not self.owns(order):
                event.update(decision="not_found", why="no such order" if order is None else "another customer's order")
                return dumps({"error": "not_found", "message": NOT_FOUND.format(n=n)}), True
            return getattr(self, name)(n, order, event)
        if name == "search_help":
            return self.search_help(str(args.get("query", "")), event)
        if name == "load_skill":
            return self.load_skill(str(args.get("name", "")), event)
        reason = re.sub(r"\s+", " ", str(args.get("reason", "")))[:80] or "the model asked for a person"
        self.handoff = reason
        event.update(decision="allow", detail=reason)
        return dumps({"result": "handed_off"}), False

    def owns(self, order: dict) -> bool:
        return order["customer"] == self.customer

    def refuse(self, event: dict, rule: str, why: str) -> tuple[str, bool]:
        event.update(decision="deny", rule=rule, detail=why)
        return dumps({"error": "invalid", "message": why}), True

    def lookup_order(self, n: int, order: dict, event: dict) -> tuple[str, bool]:
        self.amounts.add(order["total"])
        self.looked.add(n)
        refund = self.store.refund_state(n)
        if refund == "paid":
            self.refunded.add(n)
        event.update(decision="allow")
        return dumps({"order_id": n, "item": order["item"], "total_usd": money(order["total"]),
                      "status": order["status"], "refund": refund}), False

    def track_order(self, n: int, order: dict, event: dict) -> tuple[str, bool]:
        def carrier() -> dict:
            if order.get("tracking_down"):
                raise CarrierDown("carrier API timed out")
            return {"order_id": n, "status": order["status"], "carrier_note": order["carrier_note"]}

        result, failed = call_with_timeout(carrier)
        if result is None:
            self.unavailable = True
            event.update(decision="unavailable", detail=failed)
            return dumps({"error": "unavailable", "message": "Tracking is unavailable right now."}), True
        self.looked.add(n)
        event.update(decision="allow")
        return dumps(result), False

    def request_refund(self, n: int, order: dict, event: dict) -> tuple[str, bool]:
        if n not in self.looked:
            event.update(decision="deny", rule="look first", detail=f"order {n} wasn't looked up in this run")
            return dumps({"error": "look_up_first",
                          "message": f"Call lookup_order for order {n} before asking for a refund."}), True
        if order["status"] != "damaged":
            event.update(decision="deny", rule="refund rules", detail=f"status is {order['status']}")
            return dumps({"error": "not_eligible",
                          "message": "Only an order that arrived damaged can be refunded here."}), True
        amount = order["total"]
        self.amounts.add(amount)
        result = self.store.request_refund(self.run_id, self.customer, n, amount)
        if result == "waiting" and self.agent["autonomy"] == "act" and amount <= self.agent["act_limit_usd"]:
            result = self.store.decide(self.run_id, True, "autonomy:act", amount, self.pay, self.now,
                                       self.pay_timeout, self.tracer)
            if result.startswith(("failed", "unknown")):
                self.handoff = f"payment {result}"
                result = "waiting"
        if result in ("paid", "already_refunded"):
            self.refunded.add(n)
        if result == "waiting":
            self.status, self.proposed = "waiting_approval", {"order_id": n, "amount": amount}
        if result == "paid":
            self.status = "refunded"
        event.update(decision="allow", detail=result)
        return dumps({"result": result, "order_id": n, "amount_usd": money(amount)}), False

    def search_help(self, query: str, event: dict) -> tuple[str, bool]:
        found = self.library.search(query, 2)
        sections = [h.section for h in found.hits]
        for s in sections:
            self.keys.append(s.key)
            self.texts.append(s.text)
            self.amounts.update(float(m) for m in re.findall(r"\$(\d+(?:\.\d\d)?)", s.text))
            if s.removed:
                self.events.append({"type": "data_screen", "source": s.key, "removed": len(s.removed)})
        event.update(decision="allow", detail=f"{'good' if found.good else 'weak'} ({found.why})")
        return dumps({"grade": "good" if found.good else "weak",
                      "results": [{"key": s.key, "text": s.text} for s in sections]}), False

    def load_skill(self, name: str, event: dict) -> tuple[str, bool]:
        skill = next((s for s in self.library.skills if s.name == name), None)
        if skill is None:
            return self.refuse(event, "arguments", f"no skill named {name}")
        self.keys.append(skill.name)
        self.texts.append(skill.body)
        event.update(decision="allow")
        return dumps({"name": skill.name, "text": skill.body}), False


def order_number(value) -> int | None:
    if isinstance(value, bool):
        return None
    if isinstance(value, int):
        return value if 1000 <= value <= 9999 else None
    if isinstance(value, str) and re.fullmatch(r"\d{4}", value.strip()):
        return int(value.strip())
    return None
