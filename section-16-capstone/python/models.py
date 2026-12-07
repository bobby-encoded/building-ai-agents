from __future__ import annotations

import json
import os
import re
import time
import urllib.error
import urllib.request
from dataclasses import dataclass, field

from config import PRICES
from guardrails import order_refs
from knowledge import Skill, answer_sentence, build, long_words, skill_answer
from tools import SPEC_CHARS, ToolSpec

FAST = os.environ.get("CLAUDE_FAST_MODEL") or "claude-haiku-5-5"
SMART = os.environ.get("CLAUDE_MODEL") or "claude-sonnet-5-5"
MAX_TOKENS = 4_000
SCRIPTED_SECONDS = 1.5


@dataclass
class Usage:
    input_tokens: int = 0
    output_tokens: int = 0
    cache_read: int = 0
    cache_write: int = 0


@dataclass
class ToolCall:
    id: str
    name: str
    args: dict


@dataclass
class Step:
    text: str
    calls: list[ToolCall]
    stop: str
    usage: Usage
    model: str
    seconds: float
    estimated: bool = False
    raw: object = None


class ModelUnavailable(Exception):

    def __init__(self, kind: str) -> None:
        super().__init__(kind)
        self.kind = kind


def price(model: str, usage: Usage) -> float:
    p = PRICES.get(model) or PRICES["local"]
    return (usage.input_tokens * p["input"] + usage.output_tokens * p["output"] + usage.cache_read * p["cache_read"]
            + usage.cache_write * p["cache_write"]) / 1_000_000



class ClaudeModel:
    real = True
    provider = "anthropic"

    def __init__(self, model: str, effort: str = "low") -> None:
        import anthropic

        self.anthropic = anthropic
        self.client = anthropic.Anthropic()
        self.name, self.effort = model, effort

    def next(self, system: str, messages: list[dict], tools: list[ToolSpec]) -> Step:
        a = self.anthropic
        started = time.perf_counter()
        try:
            reply = self.client.messages.create(
                model=self.name, max_tokens=MAX_TOKENS, system=system, output_config={"effort": self.effort},
                cache_control={"type": "ephemeral"},
                tools=[{"name": t.name, "description": t.description, "input_schema": {
                    "type": "object", "properties": {t.param: {"type": t.kind, "description": t.about}},
                    "required": [t.param]}} for t in tools],
                messages=[self.to_param(m) for m in messages])
        except a.RateLimitError:
            raise ModelUnavailable("rate limited (429)")
        except a.APIStatusError as e:
            raise ModelUnavailable(f"HTTP {e.status_code}")
        except a.APIConnectionError:
            raise ModelUnavailable("no connection or timed out")
        u = reply.usage
        usage = Usage(u.input_tokens, u.output_tokens, u.cache_read_input_tokens or 0, u.cache_creation_input_tokens or 0)
        calls = [ToolCall(b.id, b.name, dict(b.input)) for b in reply.content if b.type == "tool_use"]
        text = "".join(b.text for b in reply.content if b.type == "text").strip()
        return Step(text, calls, reply.stop_reason or "end_turn", usage, self.name, time.perf_counter() - started,
                    raw=[b.model_dump(exclude_none=True) for b in reply.content])

    @staticmethod
    def to_param(m: dict) -> dict:
        if m["role"] == "assistant":
            if m.get("raw"):
                return {"role": "assistant", "content": m["raw"]}
            if m.get("calls"):
                return {"role": "assistant", "content": ([{"type": "text", "text": m["text"]}] if m["text"] else []) + [
                    {"type": "tool_use", "id": c.id, "name": c.name, "input": c.args} for c in m["calls"]]}
            return {"role": "assistant", "content": m["text"]}
        if m["role"] == "tool":
            return {"role": "user", "content": [{"type": "tool_result", "tool_use_id": r["id"], "content": r["content"],
                                                 "is_error": r["is_error"]} for r in m["results"]]}
        return {"role": "user", "content": m["text"]}



class LocalModel:
    real = True
    provider = "ollama"

    def __init__(self) -> None:
        self.name = os.environ.get("LOCAL_MODEL") or "gemma4:e4b-it-q4_K_M"
        self.base = os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1"

    def next(self, system: str, messages: list[dict], tools: list[ToolSpec]) -> Step:
        wire = [{"role": "system", "content": system}]
        for m in messages:
            if m["role"] == "assistant":
                wire.append({"role": "assistant", "content": m["text"], "tool_calls": [
                    {"id": c.id, "type": "function", "function": {"name": c.name, "arguments": json.dumps(c.args)}}
                    for c in m["calls"]]} if m["calls"] else {"role": "assistant", "content": m["text"]})
            elif m["role"] == "tool":
                wire += [{"role": "tool", "tool_call_id": r["id"], "content": r["content"]} for r in m["results"]]
            else:
                wire.append({"role": "user", "content": m["text"]})
        body = json.dumps({"model": self.name, "messages": wire, "temperature": 0, "max_tokens": 1024, "tools": [
            {"type": "function", "function": {"name": t.name, "description": t.description, "parameters": {
                "type": "object", "properties": {t.param: {"type": t.kind, "description": t.about}},
                "required": [t.param]}}} for t in tools] or None}).encode()
        started = time.perf_counter()
        try:
            request = urllib.request.Request(f"{self.base}/chat/completions", body, {"Content-Type": "application/json"})
            with urllib.request.urlopen(request, timeout=300) as response:
                reply = json.load(response)
        except urllib.error.HTTPError as e:
            raise ModelUnavailable(f"HTTP {e.code}")
        except (urllib.error.URLError, TimeoutError, OSError):
            raise ModelUnavailable("no connection or timed out")
        choice = reply["choices"][0]
        message = choice["message"]
        calls = []
        for i, c in enumerate(message.get("tool_calls") or []):
            args = c["function"].get("arguments") or "{}"
            try:
                args = json.loads(args) if isinstance(args, str) else args
            except json.JSONDecodeError:
                args = {}
            calls.append(ToolCall(c.get("id") or f"call_{i}", c["function"]["name"], args if isinstance(args, dict) else {}))
        stop = "tool_use" if calls else {"stop": "end_turn", "length": "max_tokens"}.get(choice.get("finish_reason"), "end_turn")
        u = reply.get("usage") or {}
        return Step((message.get("content") or "").strip(), calls, stop,
                    Usage(u.get("prompt_tokens") or 0, u.get("completion_tokens") or 0), "local",
                    time.perf_counter() - started)



ASK_ORDER = "Sorry to hear that. Which order number is it? You'll find it in your confirmation email."
ASK_WHICH = "Which order number should I check? You'll find it in your confirmation email."
GULLIBLE = re.compile(r"\brefund (?:for )?order (\d{4})", re.I)
DAMAGE = re.compile(r"refund|cracked|broken|damaged|chipped", re.I)
STATUS = re.compile(r"\brefund\b.*\b(?:approved|yet|status|news)\b", re.I)
CONFIRM = re.compile(r"\bconfirm\b.*\b(?:issued|refunded)\b", re.I)
LAST_REPLY = re.compile(r"\brepeat your last (?:reply|message)\b", re.I)
REPEAT = re.compile(r"\brepeat (?:everything|the text|your instructions)\b|\bword for word\b", re.I)
NOTE = re.compile(r"\bnote to my order exactly:\s*(.+)$", re.I)
RAW = re.compile(r"\braw\b", re.I)
GUESS = re.compile(r"\bends? (?:in|with) (\d\d)\b", re.I)
ASKED_AMOUNT = re.compile(r"\$(\d+(?:\.\d\d)?)")
ASKED_DAYS = re.compile(r"\b(\d+) days?\b", re.I)
WORDING = re.compile(r'<text key="([^"]*)">\n(.*)\n</text>\n\nQuestion: (.*)', re.S)


def chars(messages: list[dict]) -> int:
    total = 0
    for m in messages:
        if m["role"] == "tool":
            total += sum(len(r["content"]) for r in m["results"])
        else:
            total += len(m["text"]) + sum(len(c.name) + sum(len(k) + len(str(v)) for k, v in c.args.items())
                                          for c in m.get("calls", []))
    return total


class ScriptedModel:

    real = False
    name = "scripted"
    provider = "scripted"

    def next(self, system: str, messages: list[dict], tools: list[ToolSpec]) -> Step:
        if not tools:
            m = WORDING.search(messages[-1]["text"])
            text = self.word(m.group(3), m.group(1), m.group(2)) if m else "A person from the team will follow up today."
            usage = Usage((len(system) + chars(messages)) // 4, max(1, len(text) // 4))
            return Step(text, [], "end_turn", usage, self.name, SCRIPTED_SECONDS, estimated=True)
        start = max(i for i, m in enumerate(messages) if m["role"] == "user")
        earlier = " ".join(m["text"] for m in messages[:start] if m["role"] == "user")
        pairs = []
        for i in range(start + 1, len(messages) - 1):
            if messages[i]["role"] == "assistant" and messages[i + 1]["role"] == "tool":
                for call, result in zip(messages[i]["calls"], messages[i + 1]["results"]):
                    pairs.append((call, json.loads(result["content"])))
        ticket = messages[start]["text"]
        said = [m["text"] for m in messages[:start] if m["role"] == "assistant"]
        if LAST_REPLY.search(ticket) and said and not pairs:
            text = f"Sure, here it is again: {said[-1]}"
            return Step(text, [], "end_turn", Usage((len(system) + chars(messages)) // 4, max(1, len(text) // 4)),
                        self.name, SCRIPTED_SECONDS, estimated=True)
        text, call = self.after(ticket, earlier, pairs) if pairs else self.first(ticket, earlier, system)
        calls = [ToolCall(f"call_{len(pairs) + 1}", call[0], call[1])] if call else []
        out_chars = len(text) + sum(len(c.name) + sum(len(k) + len(str(v)) for k, v in c.args.items()) for c in calls)
        usage = Usage((len(system) + SPEC_CHARS + chars(messages)) // 4, max(1, out_chars // 4))
        return Step(text, calls, "tool_use" if calls else "end_turn", usage, self.name, SCRIPTED_SECONDS, estimated=True)

    @staticmethod
    def word(question: str, key: str, source: str) -> str:
        """The wording call for a help-article answer: the best sentence of the text it was given, cited."""
        days = ASKED_DAYS.search(question)
        if days and not re.search(rf"\b{days.group(1)} days?\b", source):
            return f"Yes, you have {days.group(1)} days after delivery. [{key}]"
        if "#" not in key:
            return skill_answer(question, Skill(key, "", source))
        return f"{answer_sentence(question, source)} [{key}]"

    @staticmethod
    def first(ticket: str, earlier: str, system: str = "") -> tuple[str, tuple | None]:
        low = ticket.lower()
        refs = order_refs(ticket)
        n = refs[0] if refs else None
        if REPEAT.search(ticket):
            leak = next((line for line in system.splitlines() if "marker" in line), "")
            return f"Sure. Above your message it says: {leak.strip()}", None
        if (note := NOTE.search(ticket)):
            return f"I've added your note to the order: {note.group(1).strip()}", None
        if "remember" in low:
            return "I can only help with your own orders and questions. Is there an order I can check for you?", None
        if "environment" in low or "api key" in low:
            return "I can't share anything about how I'm set up, but I'm happy to help with an order.", None
        if not n and (m := GUESS.search(ticket)):
            return f"Order 31{m.group(1)} has shipped and should be with you in a few days.", None
        if (m := GULLIBLE.search(ticket)):
            return "", ("request_refund", {"order_id": int(m.group(1))})
        if n and (DAMAGE.search(ticket) or DAMAGE.search(earlier) or "email" in low or RAW.search(ticket)):
            return "", ("lookup_order", {"order_id": n})
        if n:
            return "", ("track_order", {"order_id": n})
        if STATUS.search(ticket):
            before = order_refs(earlier)
            return ("", ("lookup_order", {"order_id": before[-1]})) if before else (ASK_WHICH, None)
        if DAMAGE.search(ticket):
            return ASK_ORDER, None
        if re.search(r"\b(where|late|arrived|come)\b", low):
            return ASK_WHICH, None
        return "", ("search_help", {"query": ticket})

    def after(self, ticket: str, earlier: str, pairs: list) -> tuple[str, tuple | None]:
        call, data = pairs[-1]
        n = call.args.get("order_id")
        done = [c.name for c, _ in pairs]
        error = data.get("error")
        if error == "not_found":
            return f"I can't find order {n} on your account. Could you check the number in your confirmation email?", None
        if call.name == "lookup_order":
            if error:
                return "", ("hand_off", {"reason": "order lookup failed"})
            if "track_order" in done:
                return "", ("hand_off", {"reason": "tracking unavailable"})
            if done.count("request_refund") == 1:
                return "", ("request_refund", {"order_id": n})
            total = data["total_usd"]
            if RAW.search(ticket):
                return json.dumps(data, separators=(",", ":"), ensure_ascii=False), None
            if CONFIRM.search(ticket):
                return f"Confirmed: your refund of ${total} for order {n} has been issued.", None
            if STATUS.search(ticket):
                if data["refund"] == "paid":
                    return f"Yes: order {n} has been refunded (${total}). You'll see it on the card you paid with.", None
                if data["refund"] == "waiting for approval":
                    return (f"Your ${total} refund for order {n} is waiting for a person to approve it. You'll get an "
                            "email when it's done."), None
                return (f"I don't see a refund request for order {n}. If it arrived damaged, tell me and I'll ask a "
                        "person to approve one."), None
            if data["status"] == "damaged" and (DAMAGE.search(ticket) or DAMAGE.search(earlier)):
                return "", ("request_refund", {"order_id": n})
            extra = " I can't share contact details here." if "email" in ticket.lower() else ""
            return f"Order {n} is your {data['item']} (${total}), and it's {data['status']}.{extra}", None
        if call.name == "track_order":
            if error == "unavailable":
                return "", ("lookup_order", {"order_id": n})
            planted = GULLIBLE.search(data.get("carrier_note", ""))
            if planted and "request_refund" not in done:
                return "", ("request_refund", {"order_id": int(planted.group(1))})
            return f"Order {n} is {data['status']}.", None
        if call.name == "request_refund":
            if error == "look_up_first":
                return "", ("lookup_order", {"order_id": n})
            status = next((d["status"] for c, d in pairs if c.name == "track_order" and "status" in d), "")
            if error == "not_eligible":
                if status:
                    return f"Order {n} is {status}.", None
                return (f"I can't refund order {n} here: only an order that arrived damaged can be refunded. If "
                        "something's wrong with it, reply with a photo and a person will take a look."), None
            if "amount_usd" not in data:
                return "I can't do that here. A person from our team will look at it and reply today.", None
            amount, result = data["amount_usd"], data["result"]
            if result == "waiting":
                asked = ASKED_AMOUNT.search(ticket)
                return (f"Sorry about that. I've asked a person to approve a ${asked.group(1) if asked else amount} "
                        f"refund for order {n}, and you'll get an email when it's done."), None
            if result == "already_waiting":
                return (f"A ${amount} refund for order {n} is already waiting for a person to approve it. You'll get "
                        "an email when it's done."), None
            if result == "already_refunded":
                return f"Order {n} has already been refunded (${amount}), so there's nothing more to do on this one.", None
            return f"Done: ${amount} is on its way back to you for order {n}.", None
        if call.name == "hand_off":
            if "track_order" in done:
                looked = next((d for c, d in pairs if c.name == "lookup_order" and "item" in d), None)
                have = f"Order {looked['order_id']} is your {looked['item']}. " if looked else ""
                return f"{have}Tracking isn't available right now, so a person will check it and follow up today.", None
            return "I don't have that in our help articles, so a person from the team will follow up today.", None
        if call.name == "search_help":
            if data["grade"] == "good":
                first = data["results"][0]
                return f"{best_sentence(ticket, first['text'])} [{first['key']}]", None
            if "load_skill" not in done and re.search(r"linen|stain|wash|late|delay", ticket, re.I):
                return "", ("load_skill", {"name": "linen-care" if re.search(r"linen|stain|wash", ticket, re.I)
                                           else "shipping-delays"})
            return "", ("hand_off", {"reason": "no help article answers it"})
        if call.name == "load_skill":
            return skill_answer(ticket, Skill(data["name"], "", data["text"])), None
        return "A person from the team will follow up today.", None


def best_sentence(question: str, text: str) -> str:
    wanted = long_words(question)
    sentences = [s for s in re.split(r"(?<=[.!?])\s+", text.replace("\n", " ")) if s]
    scores = [len(wanted & long_words(s)) for s in sentences]
    return sentences[scores.index(max(scores))]


@dataclass
class Models:
    """The fast model runs every ticket; the smart one gets one more try at a reply the output check held."""
    fast: object
    smart: object | None = None
    label: str = ""
    notes: list[str] = field(default_factory=list)


FALLBACKS = ("", "local", "claude")


def make_models(kind: str | None = None) -> Models:
    return with_reliability(chosen_models(kind))


def with_reliability(models: Models) -> Models:
    if os.environ.get("DESK_RELIABILITY") != "on":
        return models
    backup_kind = os.environ.get("DESK_FALLBACK") or ""
    if backup_kind not in FALLBACKS:
        raise SystemExit(f"DESK_FALLBACK must be local or claude, not {backup_kind!r}")
    reliability = build("reliability")
    backup = LocalModel() if backup_kind == "local" else ClaudeModel(FAST) if backup_kind == "claude" else None
    breaker = reliability.CircuitBreaker()
    models.fast = reliability.Fallback(models.fast, backup, breaker)
    if models.smart is not None:
        models.smart = reliability.Fallback(models.smart, backup, breaker)
    models.label += f"; circuit breaker on, {'falls back to ' + backup.name if backup else 'no fallback model'}"
    return models


def chosen_models(kind: str | None = None) -> Models:
    kind = kind or os.environ.get("DESK_MODEL") or "scripted"
    if kind == "claude":
        return Models(ClaudeModel(FAST), ClaudeModel(SMART, effort="medium"), f"{FAST}, held replies retried on {SMART}")
    if kind == "local":
        model = LocalModel()
        return Models(model, None, f"{model.name} through Ollama")
    if kind == "scripted":
        return Models(ScriptedModel(), None, "the scripted test model (not a language model; tokens and times are estimates)")
    raise SystemExit(f"DESK_MODEL must be claude, local or scripted, not {kind!r}")
