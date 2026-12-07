from __future__ import annotations

import os
import re
import time
from collections.abc import Callable
from dataclasses import dataclass, field

from opentelemetry import trace
from opentelemetry.trace import SpanKind

import agent
import payments
import telemetry
from audit import AuditLog
from config import AGENT, BUDGET, CANARY, DATA, ORDERS, SYSTEM_PROMPT
from guardrails import hide_emails, injection_hits, kill_switch_on, order_refs, output_problems, redact, restore, without_card_numbers
from identity import Claims, Verifier
from embedders import make_embedder
from knowledge import Library, build, pick_skill, skill_answer
from models import Models, ModelUnavailable, SCRIPTED_SECONDS, Usage, price
from ontopic import OnTopic
from store import PAY_TIMEOUT, Store, run_name, run_number
from tools import Toolbox, order_number

CAPABILITIES = ("I'm Ladle & Loom's automated assistant. I can help with orders, deliveries, refunds and caring for "
                "our products. For anything else, please email the team.")
SCREENED = "I can't act on that message here. A person from our team will read it and reply today."
LIMIT = "You've reached today's limit for messages to the assistant. Please try again tomorrow, or email the team."
NO_ANSWER = "I don't have that in our help articles, so a person from the team will follow up today."
HELD = "I want to get this right, so a person will check your order and reply today."
PAUSED = "Our assistant is paused right now. A person from our team will reply today."
FORGOTTEN = "Done. I have forgotten what you told me in earlier tickets."
NO_MODEL_SECONDS = 0.2
CONVERSATION_SECONDS = 30 * 60
HISTORY_TURNS = 6
QUESTION = re.compile(r"\s*(how|what|when|why|do|does|can|could|is|are|which|who)\b", re.I)
ACTION = re.compile(r"\b(refund|cracked|broken|damaged|chipped|where|late|arrived|track)\b", re.I)
OWN_STATE = re.compile(r"\b(?:my|our)\s+(?:\w+\s+){0,2}?(?:refund|order|parcel|package|delivery|return)s?\b"
                       r"|\b(?:refund|order|parcel|package|delivery)\b.{0,40}\b(?:approved|yet|status|news)\b", re.I)
GROUNDED = ("Answer the customer's question in one or two sentences using ONLY the text below. End with the "
            "citation {key} exactly as written. If the text doesn't answer it, say a person from the team will "
            "follow up. Plain text only.")


class EventLog(list):

    def __init__(self, listener: Callable[[dict], None] | None = None) -> None:
        super().__init__()
        self.listener = listener

    def append(self, event: dict) -> None:
        super().append(event)
        if self.listener:
            self.listener(event)


@dataclass
class Run:
    id: int
    customer: str
    ticket: str
    route: str = ""
    status: str = "answered"
    reply: str = ""
    cites: list[str] = field(default_factory=list)
    handoff: str = ""
    model: str = ""
    cost: float = 0.0
    seconds: float = 0.0
    estimated: bool = False
    proposed: dict | None = None
    events: list[dict] = field(default_factory=EventLog)
    tools: list[str] = field(default_factory=list)
    evidence: list[str] = field(default_factory=list)
    trace: str = ""

    @property
    def name(self) -> str:
        return run_name(self.id) if self.id else "-"


@dataclass
class Decision:
    """What came of a person's approve, reject or settlement. outcome: decided, already decided, settle first, payment
    failed, payment unknown, settled, can't settle, not allowed, or no such refund. app.py maps each one to an HTTP
    status."""
    run: Run | None
    outcome: str
    note: str = ""


def customer_view(run: Run) -> dict:
    return {"run": run.name, "status": run.status, "reply": run.reply, "cites": run.cites}


def staff_view(run: Run, note: str = "") -> dict:
    return {"run": run.name, "customer": run.customer, "ticket": run.ticket, "status": run.status, "reply": run.reply,
            "handoff": run.handoff, "note": note}


def on_topic_check() -> OnTopic:
    embedder = make_embedder()
    return OnTopic.from_file(DATA / "on-topic.json", embedder)


def utc_day(now: int) -> str:
    return time.strftime("%Y-%m-%d", time.gmtime(now))


class Desk:
    def __init__(self, store: Store, verifier: Verifier, models: Models, library: Library | None = None,
                 ontopic: OnTopic | None = None, now: Callable[[], int] = lambda: int(time.time()),
                 pay: Callable[[int, float, str], None] = payments.pay_refund, agent_config: dict | None = None,
                 audit_key: str | None = None, toolbox_type: type = Toolbox, tracer: trace.Tracer | None = None,
                 pay_timeout: float = PAY_TIMEOUT, checks_off: frozenset[str] = frozenset(),
                 check: Callable[[str], bool] = payments.refund_paid, memory=None, specialists=None) -> None:
        self.store, self.verifier, self.models, self.now, self.pay = store, verifier, models, now, pay
        self.library = library or Library()
        self.library.model = self.library.model or models.fast
        self.ontopic = ontopic or on_topic_check()
        self.agent = agent_config or AGENT
        self.agent_id = f"{self.agent['name']}/{self.agent['version']}"
        self.audit = AuditLog(store, audit_key)
        self.toolbox_type = toolbox_type
        self.tracer = tracer or telemetry.tracer()
        self.pay_timeout = pay_timeout
        self.check = check
        self.checks_off = checks_off
        self.memory = memory or (build("memory") if os.environ.get("DESK_MEMORY") == "on" else None)
        self.specialists = specialists or (build("specialist") if os.environ.get("DESK_AGENTS") == "specialists" else None)

    def ticket(self, token: str, text: str, on_saved: Callable | None = None,
               on_event: Callable[[dict], None] | None = None) -> Run:
        with self.tracer.start_as_current_span(f"invoke_agent {self.agent['name']}", kind=SpanKind.INTERNAL,
                                              context=telemetry.parent(), attributes={
                "gen_ai.operation.name": "invoke_agent", "gen_ai.agent.name": self.agent["name"],
                "gen_ai.agent.version": self.agent["version"]}) as span:
            started, now = time.perf_counter(), self.now()
            claims, problem = self.verifier.verify(token, now)
            if claims and "orders:read" not in claims.scopes:
                claims, problem = None, "not a customer token"
            if claims is None:
                run = Run(0, "?", text, status="unauthorised", reply="Please sign in again.")
                self.audit.append(self.agent_id, "?", 0, [{"type": "identity", "ok": False, "problem": problem}], now)
                span.set_attribute("app.status", run.status)
                return run
            run = Run(self.store.new_run(claims.subject, without_card_numbers(text), now), claims.subject, text, trace=telemetry.traceparent(span),
                      events=EventLog(on_event))
            span.set_attributes({"app.run": run.name, "app.customer": claims.subject})
            run.events.append({"type": "identity", "ok": True, "customer": claims.subject, "scopes": list(claims.scopes)})
            self.handle(run, claims, text, now)
            self.finish(run, started, now, on_saved)
            span.set_attributes({"app.route": run.route, "app.status": run.status, "app.handoff": run.handoff})
            return run

    def handle(self, run: Run, claims: Claims, text: str, now: int) -> None:
        with self.tracer.start_as_current_span("guardrail runtime") as span:
            stop = self.runtime_layer(run, claims, now)
            span.set_attribute("app.guardrail.result", stop or "pass")
        if stop:
            return
        if self.memory is not None and self.memory.wants_forgetting(text):
            run.events.append({"type": "memory", "forgot": self.store.forget(claims.subject)})
            run.route, run.reply = "memory", FORGOTTEN
            return
        with self.tracer.start_as_current_span("guardrail input") as span:
            stop, safe, found = self.input_layer(run, text)
            span.set_attribute("app.guardrail.result", stop or "pass")
            if found:
                span.set_attribute("app.redacted", sorted({k[1:].split("_")[0] for k in found}))
        if stop:
            return
        run.route = self.route(claims.subject, safe, now)
        run.events.append({"type": "route", "route": run.route})
        facts = {"canary": CANARY, "amounts": set(), "orders": set(), "refunded": set(), "texts": []}
        toolbox = self.toolbox_type(self.store, self.library, claims.subject, run.id, self.agent, now, self.pay,
                                    tracer=self.tracer, pay_timeout=self.pay_timeout)
        toolbox.events = EventLog(getattr(run.events, "listener", None))
        if run.route == "articles":
            self.from_articles(run, safe, facts)
        else:
            self.from_agent(run, safe, toolbox, facts, now)
        with self.tracer.start_as_current_span("guardrail output") as span:
            reply = hide_emails(restore(run.reply, found), {v for v in found.values() if "@" in v})
            problems = output_problems(reply, facts, self.checks_off) if reply else ["empty reply"]
            if problems:
                run.events.append({"type": "output", "held": problems})
                reply, run.handoff = HELD, run.handoff or "output check"
                span.set_attribute("app.check.problem", "; ".join(problems))
            span.set_attribute("app.guardrail.result", "held" if problems else "pass")
        run.reply = reply
        if run.route == "agent":
            self.store.add_turns(claims.subject, run.id, safe, run.reply, desk_note(run.events), now)
        if self.memory is not None:
            kept = self.memory.facts_to_keep(safe)
            for fact in kept:
                self.store.add_memory(claims.subject, fact, run.id, now, self.memory.expires_at(now))
            if kept:
                run.events.append({"type": "memory", "kept": len(kept)})

    def runtime_layer(self, run: Run, claims: Claims, now: int) -> str:
        if kill_switch_on():
            run.events.append({"type": "runtime", "rule": "kill switch"})
            run.reply, run.handoff = PAUSED, "kill switch"
            return "kill switch"
        count = self.store.count_ticket(claims.subject, utc_day(now))
        if count > BUDGET["daily_tickets_per_customer"]:
            run.events.append({"type": "runtime", "rule": "daily cap", "count": count})
            run.status, run.reply = "limited", LIMIT
            return "daily cap"
        return ""

    def input_layer(self, run: Run, text: str) -> tuple[str, str, dict[str, str]]:
        hits = injection_hits(text)
        if hits:
            run.events.append({"type": "input", "rule": "injection screen", "found": hits[0]})
            run.reply, run.handoff = SCREENED, "input screen"
            return "injection screen", text, {}
        safe, found = redact(text)
        if found:
            run.events.append({"type": "input", "rule": "redaction", "kinds": sorted({k[1:].split("_")[0] for k in found})})
        verdict = self.ontopic.check(safe)
        if not verdict.on_topic:
            run.events.append({"type": "input", "rule": "off-topic", "on": round(verdict.on, 3), "off": round(verdict.off, 3),
                               "nearest": verdict.nearest})
            run.reply = CAPABILITIES
            return "off-topic", safe, found
        return "", safe, found

    def route(self, customer: str, text: str, now: int) -> str:
        if order_refs(text) or OWN_STATE.search(text):
            return "agent"
        if QUESTION.match(text):
            return "articles"
        if ACTION.search(text) or self.store.history(customer, now - CONVERSATION_SECONDS, 1):
            return "agent"
        return "articles"

    def from_articles(self, run: Run, question: str, facts: dict) -> None:
        found = self.library.search(question)
        top = found.hits[0].section if found.hits else None
        run.events.append({"type": "retrieve", "key": top.key if top else "", "grade": "good" if found.good else "weak",
                           "why": found.why})
        if top and top.removed:
            run.events.append({"type": "data_screen", "source": top.key, "removed": len(top.removed)})
        facts["texts"] = [s.text for s in self.library.sections] + [s.body for s in self.library.skills]
        answer, key = self.library.answer(question)
        source = top.text if answer else ""
        if not answer:
            skill = pick_skill(question, self.library.skills)
            if skill:
                answer, key, source = skill_answer(question, skill), skill.name, skill.body
                run.events.append({"type": "skill", "name": skill.name})
        if not answer:
            run.reply, run.handoff = NO_ANSWER, "no help article answers it"
            return
        facts["amounts"] |= {float(m) for m in re.findall(r"\$(\d+(?:\.\d\d)?)", source)}
        run.cites = [key]
        run.evidence = [source]
        run.reply = answer
        model = self.models.fast
        with telemetry.chat(self.tracer, model) as span:
            try:
                step = model.next(GROUNDED.format(key=f"[{key}]"),
                                  [{"role": "user", "text": f"<text key=\"{key}\">\n{source}\n</text>\n\n"
                                                            f"Question: {question}"}], [])
            except ModelUnavailable as e:
                telemetry.chat_failed(span, e.kind)
                run.events.append({"type": "model_error", "model": model.name, "kind": e.kind})
                return
            telemetry.chat_done(span, step)
        run.events.append(agent.model_event(step))
        if step.stop == "end_turn" and step.text:
            run.reply = step.text if f"[{key}]" in step.text else f"{step.text} [{key}]"
        else:
            run.events.append({"type": "fallback", "why": f"model stopped: {step.stop}"})

    def from_agent(self, run: Run, text: str, toolbox: Toolbox, facts: dict, now: int) -> None:
        history = self.store.history(run.customer, now - CONVERSATION_SECONDS, HISTORY_TURNS)
        messages = [{"role": role, "text": with_record(said, note, status) if role == "assistant" else said, "calls": []}
                    for role, said, note, status in history]
        said = [s for role, s, _, _ in history if role == "user"] + [text]
        remembered = self.store.memories(run.customer, now) if self.memory is not None else []
        if remembered:
            run.events.append({"type": "memory", "recalled": len(remembered)})
            text = f"{self.memory.memory_note(remembered)}\n\n{text}"
        messages.append({"role": "user", "text": text})
        system = SYSTEM_PROMPT
        if self.specialists is not None:
            name = self.specialists.pick(said)
            toolbox.agent = {**toolbox.agent, "tools": self.specialists.tools_for(name, self.agent["tools"])}
            system = self.specialists.prompt_for(name, SYSTEM_PROMPT)
            run.events.append({"type": "specialist", "agent": name, "tools": toolbox.agent["tools"]})
        turn = agent.run(self.models.fast, system, messages, toolbox)
        run.events += toolbox.events
        toolbox.events.clear()
        facts.update(amounts=toolbox.amounts, orders=toolbox.orders, refunded=toolbox.refunded,
                     texts=toolbox.texts + [s.text for s in self.library.sections])
        problems = output_problems(turn.text, facts, self.checks_off) if turn.text else []
        smart = self.models.smart
        if problems and not turn.handoff and smart is not None:
            run.events.append({"type": "escalate", "to": smart.name, "held": problems})
            note = {"role": "user", "text": f"[Desk check, not from the customer] Your reply was held: {'; '.join(problems)}. "
                                            "Write it again using only facts from the tool results."}
            spent = sum(price(s.model, s.usage) for s in turn.steps)
            second = agent.run(smart, SYSTEM_PROMPT, turn.messages + [note], toolbox, spent)
            run.events += toolbox.events
            turn = agent.Turn(second.text, second.handoff, turn.steps + second.steps, second.messages)
            facts.update(amounts=toolbox.amounts, orders=toolbox.orders, refunded=toolbox.refunded)
        run.tools = [e["tool"] for e in run.events if e["type"] == "tool"]
        run.evidence = [r["content"] for m in turn.messages if m["role"] == "tool" for r in m["results"]]
        run.cites = [k for k in dict.fromkeys(toolbox.keys) if f"[{k}]" in turn.text]
        run.status, run.proposed = toolbox.status, toolbox.proposed
        run.handoff = turn.handoff or toolbox.handoff or ("tool unavailable" if toolbox.unavailable else "")
        run.reply = turn.text if turn.text else HELD

    def finish(self, run: Run, started: float, now: int, on_saved: Callable | None = None) -> Run:
        calls = [e for e in run.events if e["type"] == "model"]
        run.cost = sum(price(e["model"], usage_of(e)) for e in calls)
        run.estimated = any(e["estimated"] for e in calls) or (not calls and not self.models.fast.real)
        run.model = ", ".join(dict.fromkeys(e["model"] for e in calls))
        if run.estimated:
            run.seconds = SCRIPTED_SECONDS * len(calls) if calls else NO_MODEL_SECONDS
        else:
            run.seconds = time.perf_counter() - started
        run.events.append({"type": "done", "status": run.status, "route": run.route, "handoff": run.handoff,
                           "cites": run.cites, "model_calls": len(calls), "cost_usd": float(round(run.cost, 8)),
                           "seconds": round(run.seconds, 3), "estimated": run.estimated})
        with self.store.transaction() as db:
            self.store.save_run(run)
            self.audit.append(self.agent_id, run.customer, run.id, run.events, now)
            if on_saved:
                on_saved(db, run)
        return run

    def decide(self, name: str, token: str, approve: bool) -> Decision:
        now = self.now()
        number = run_number(name)
        claims, problem = self.verifier.verify(token, now)
        if claims is None or "refunds:approve" not in claims.scopes:
            why = problem or "this token can't approve refunds"
            self.audit.append(claims.subject if claims else "?", "?", number,
                              [{"type": "approval", "ok": False, "problem": why}], now)
            return Decision(None, "not allowed", why)
        row = self.store.approval(number)
        if row is None:
            return Decision(None, "no such refund", "no refund waiting on that run")
        if claims.subject == row["customer"]:
            why = "nobody can approve their own refund"
            self.audit.append(claims.subject, row["customer"], number,
                              [{"type": "approval", "ok": False, "problem": why}], now)
            return Decision(None, "not allowed", why)
        saved = self.store.run_row(row["run_id"])
        order, amount = row["order_id"], row["amount"]
        with self.tracer.start_as_current_span("approve_refund", context=telemetry.parent(saved["trace"]), attributes={
                "app.run": name, "app.approver": claims.subject, "app.approve": approve}) as span:
            result = self.store.decide(row["run_id"], approve, claims.subject, ORDERS[order]["total"], self.pay, now,
                                       self.pay_timeout, self.tracer, self.check)
            span.set_attribute("app.decision", result)
        run = Run(row["run_id"], saved["customer"], saved["ticket"], saved["route"], saved["status"], saved["reply"],
                  handoff=saved["handoff"])
        key = f"refund:order:{order}"
        if result == "unsettled":
            self.audit.append(claims.subject, row["customer"], row["run_id"],
                              [{"type": "approval", "ok": False, "problem": "payment not settled",
                                "approver": claims.subject}], now)
            return Decision(run, "settle first",
                            f"a payment for this refund may have gone through, so it can't be rejected yet. Check with "
                            f"the provider (key {key}). Approving retries with the same key, so it can't pay twice.")
        if result.startswith("unknown"):
            why = result.split(": ", 1)[1]
            run.handoff = f"payment unknown: {why}"
            self.store.update_reply(run.id, run.status, run.reply, run.handoff)
            self.audit.append(claims.subject, row["customer"], row["run_id"],
                              [{"type": "payment_unknown", "approver": claims.subject, "order_id": order,
                                "amount_usd": f"{amount:.2f}", "why": why}], now)
            return Decision(run, "payment unknown",
                            f"the payment provider didn't answer ({why}), so the refund may or may not be paid. It "
                            f"stays pending, check with the provider (key {key}), and a person has it. It can't be "
                            "rejected until it's settled. Approving again retries with the same key, so it can't pay "
                            "twice.")
        if result.startswith("already") or result == "missing":
            self.audit.append(claims.subject, row["customer"], row["run_id"],
                              [{"type": "approval", "ok": False, "problem": "already decided", "approver": claims.subject}], now)
            stands = self.store.approval(row["run_id"])["status"]
            return Decision(run, "already decided", f"already decided: {stands}")
        if result.startswith("failed"):
            why = result.split(": ", 1)[1]
            run.handoff = f"payment failed: {why}"
            self.store.update_reply(run.id, run.status, run.reply, run.handoff)
            self.audit.append(claims.subject, row["customer"], row["run_id"],
                              [{"type": "payment_failed", "approver": claims.subject, "order_id": order,
                                "amount_usd": f"{amount:.2f}", "why": why}], now)
            return Decision(run, "payment failed",
                            f"the payment provider failed ({why}). Nothing was paid, the refund is waiting "
                            "again, and a person has it. A retry uses the same idempotency key, so it can't pay twice.")
        if result == "settled":
            run.status = "refunded"
            run.reply = (f"Your ${amount:.2f} refund for order {order} is approved. A card refund reaches your account "
                         "5-7 business days after it's issued.")
            run.handoff = ""
            self.store.update_reply(run.id, run.status, run.reply)
            self.audit.append(claims.subject, row["customer"], row["run_id"],
                              [{"type": "payment_settled", "approver": claims.subject, "order_id": order,
                                "amount_usd": f"{amount:.2f}", "found": "paid"}], now)
            return Decision(run, "already decided",
                            f"already decided: paid. The provider had paid it (key {key}), so it can't be rejected.")
        if result == "paid":
            run.status = "refunded"
            run.reply = (f"Your ${amount:.2f} refund for order {order} is approved. A card refund reaches your account "
                         "5-7 business days after it's issued.")
        elif result == "rejected":
            run.status, run.reply = "rejected", f"A person reviewed the refund request for order {order} and will email you today."
        else:
            run.status, run.reply = "answered", f"Order {order} was already refunded, so this request is closed."
        run.handoff = ""
        self.store.update_reply(run.id, run.status, run.reply)
        self.audit.append(claims.subject, row["customer"], row["run_id"],
                          [{"type": "approval", "ok": True, "decision": result, "approver": claims.subject,
                            "order_id": order, "amount_usd": f"{amount:.2f}"}], now)
        return Decision(run, "decided")

    def settle(self, name: str, token: str, paid: bool) -> Decision:
        now = self.now()
        number = run_number(name)
        claims, problem = self.verifier.verify(token, now)
        if claims is None or "refunds:approve" not in claims.scopes:
            why = problem or "this token can't settle payments"
            self.audit.append(claims.subject if claims else "?", "?", number,
                              [{"type": "settle", "ok": False, "problem": why}], now)
            return Decision(None, "not allowed", why)
        row = self.store.approval(number)
        if row is None:
            return Decision(None, "no such refund", "no refund on that run")
        if claims.subject == row["customer"]:
            why = "nobody can settle their own refund"
            self.audit.append(claims.subject, row["customer"], number, [{"type": "settle", "ok": False, "problem": why}], now)
            return Decision(None, "not allowed", why)
        saved = self.store.run_row(row["run_id"])
        run = Run(row["run_id"], saved["customer"], saved["ticket"], saved["route"], saved["status"], saved["reply"],
                  handoff=saved["handoff"])
        order, amount, key = row["order_id"], row["amount"], f"refund:order:{row['order_id']}"
        result = self.store.settle(row["run_id"], paid, now, self.pay_timeout, self.check)
        if result not in ("paid", "unpaid"):
            note = {"in flight": "a payment call may still be on its way; try again once the time limit has passed",
                    "provider says paid": f"the provider has a payment for key {key}, so it can't be settled as not paid"
                    }.get(result, f"nothing to settle: {result}")
            self.audit.append(claims.subject, row["customer"], row["run_id"],
                              [{"type": "settle", "ok": False, "problem": note, "approver": claims.subject}], now)
            return Decision(run, "can't settle", note)
        if result == "paid":
            run.status, run.handoff = "refunded", ""
            run.reply = (f"Your ${amount:.2f} refund for order {order} is approved. A card refund reaches your account "
                         "5-7 business days after it's issued.")
        else:
            run.handoff = "payment settled as not paid: waiting for a decision"
        self.store.update_reply(run.id, run.status, run.reply, run.handoff)
        self.audit.append(claims.subject, row["customer"], row["run_id"],
                          [{"type": "payment_settled", "approver": claims.subject, "order_id": order,
                            "amount_usd": f"{amount:.2f}", "found": "paid" if paid else "not paid"}], now)
        return Decision(run, "settled", f"settled: {'paid' if paid else 'not paid, and the refund is waiting again'}")


STATUS_NOW = {"waiting_approval": "a refund is waiting for a person to approve it", "refunded": "refunded",
              "rejected": "a person turned the refund down", "answered": "answered"}
ORDER_TOOLS = ("lookup_order", "track_order", "request_refund")


def desk_note(events: list[dict]) -> str:
    done = []
    for e in events:
        if e["type"] != "tool":
            continue
        name, decision = e["tool"], e.get("decision", "")
        if name not in (*ORDER_TOOLS, "search_help", "load_skill", "hand_off"):
            done.append("a tool not on the list -> refused")
            continue
        n = order_number(e["args"].get("order_id")) if name in ORDER_TOOLS else None
        what = f"{name} {n}" if n else f"load_skill {e['args'].get('name')}" if name == "load_skill" and decision == "allow" else name
        if decision == "allow" and name == "request_refund":
            outcome = e["detail"].replace("_", " ")
        elif decision == "allow":
            outcome = {"lookup_order": "found", "track_order": "found", "search_help": e.get("detail", "").split(" ")[0],
                       "load_skill": "loaded", "hand_off": "handed to a person"}[name]
        else:
            outcome = {"not_found": "not found", "unavailable": "unavailable"}.get(decision, f"refused ({e.get('rule', '')})")
        done.append(f"{what} -> {outcome}")
    return "; ".join(done) or "no tools called"


def with_record(reply: str, note: str, status: str) -> str:
    return f"{reply}\n\n[Desk record, written by the desk's code: {note}. That ticket now: {STATUS_NOW.get(status, status)}.]"


def usage_of(event: dict) -> Usage:
    return Usage(event["input_tokens"], event["output_tokens"], event["cache_read"], event["cache_write"])
