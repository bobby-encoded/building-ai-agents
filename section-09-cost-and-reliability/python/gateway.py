from __future__ import annotations

import http.client
import json
import os
import sys
import time
from typing import Any

import injection
import sse_server
import telemetry
from llm import (
    FALLBACK_MODEL,
    FAST_MODEL,
    PRICES,
    SMART_MODEL,
    LlmError,
    SHORT_MAX_TOKENS,
    CutOffError,
    LlmResult,
    OfflineTransport,
    Transport,
    cost_usd,
    estimate_tokens,
    make_transport,
    reply_text,
)
import budget
import semantic_router as sr
from resilience import CircuitBreaker, CircuitOpenError, RetryPolicy, TenantLimiter, call_with_resilience


def header(title: str) -> None:
    print(f"\n=== {title} ===")


def step(label: str, text: str) -> None:
    print(f"  [{label}] {text}")


def note(text: str) -> None:
    print(f"  // {text}")


def demo_stream(transport: Transport) -> None:
    header("1 Streaming: time-to-first-token + SSE + cancel on disconnect")
    started = time.perf_counter()
    first_token_at: float | None = None
    print("  [tokens] ", end="", flush=True)
    for text in transport.stream(model=FAST_MODEL, system="Answer in two sentences.", user="Why stream LLM output?"):
        if first_token_at is None:
            first_token_at = time.perf_counter()
        print(text, end="", flush=True)
    total = time.perf_counter() - started
    print()
    ttft = (first_token_at or time.perf_counter()) - started
    step("timing", f"time-to-first-token {ttft * 1000:.0f} ms, total {total * 1000:.0f} ms")

    server = sse_server.start(transport, port=8790)
    try:
        connection = http.client.HTTPConnection("127.0.0.1", 8790, timeout=5)
        connection.request("GET", "/chat?q=hello")
        response = connection.getresponse()
        step("sse", f"HTTP {response.status} {response.getheader('Content-Type')}")
        events = 0
        while events < 3:
            line = response.readline().decode().strip()
            if line.startswith("data:"):
                events += 1
                step("sse", line)
        response.close()
        connection.close()
        deadline = time.monotonic() + 3
        while not sse_server.disconnect_log and time.monotonic() < deadline:
            time.sleep(0.05)
        step("server", sse_server.disconnect_log[-1] if sse_server.disconnect_log else "server still streaming")
    finally:
        server.shutdown()
    note("SSE = one long HTTP response, server -> client only, auto-reconnect, works through most proxies.")


HANDBOOK = " ".join(
    f"Policy {i}: agents must verify the order id, quote the refund window of 30 days, and state that "
    f"refunds reach the card in 5-7 business days; escalate chargebacks to tier 2 within one hour."
    for i in range(1, 121)
)


def demo_cache(transport: Transport) -> None:
    header("2 Prompt caching: big stable system prompt, cache_control breakpoint")
    if isinstance(transport, OfflineTransport):
        note("OFFLINE: usage numbers are simulated with the same rules as the API")
    step("prompt", f"system prompt ~{estimate_tokens(HANDBOOK)} tokens (well above the minimum cacheable size)")
    total_cached = 0.0
    for call in (1, 2, 3):
        result = transport.complete(
            model=SMART_MODEL, system=HANDBOOK, user=f"Question {call}: how long do refunds take?", cache_system=True
        )
        u = result.usage
        cost = cost_usd(result.model, u)
        total_cached += cost
        step(
            f"call {call}",
            f"input={u.input_tokens} cache_write={u.cache_creation_input_tokens} cache_read={u.cache_read_input_tokens} "
            f"output={u.output_tokens} cost=${cost:.5f}",
        )

    price = PRICES[SMART_MODEL]
    system_tokens = estimate_tokens(HANDBOOK)
    uncached_per_call = (system_tokens * price["input"] + 50 * price["output"]) / 1_000_000
    step("compare", f"3 calls uncached ~${uncached_per_call * 3:.5f} vs cached ${total_cached:.5f}")
    note("A cache write costs a little more than plain input, a read far less. Current multipliers: README, 'What changed'.")
    note("Order the prompt stable -> volatile: tools, system, examples, THEN the user turn. Any change before the breakpoint misses.")


HELP_ARTICLES = ("refunds", "returns", "shipping")
ROUTE_SYSTEM = (
    "Answer the Ladle & Loom customer briefly, only from the help articles below. "
    "List the articles you used in cited_articles. Also rate your confidence from 0 to 1.\n"
    "refunds: Items damaged in transit get a full refund within 30 days of delivery. A card refund reaches the account "
    "5-7 business days after we issue it.\n"
    "returns: Most items can be returned within 30 days of delivery, for any reason. Items must be unused and in their "
    "original packaging.\n"
    "shipping: Standard shipping takes 3-5 business days within the United States; express takes 1-2."
)
ROUTE_SCHEMA = {
    "type": "object",
    "properties": {
        "answer": {"type": "string"},
        "cited_articles": {"type": "array", "items": {"type": "string"}},
        "confidence": {"type": "number"},
    },
    "required": ["answer", "cited_articles", "confidence"],
    "additionalProperties": False,
}


def check_answer(result: LlmResult) -> tuple[dict[str, Any] | None, list[str]]:
    try:
        parsed = json.loads(reply_text(result))
    except CutOffError as error:
        return None, [str(error)]
    except json.JSONDecodeError:
        return None, ["not JSON"]
    problems = [f"missing '{key}'" for key in ROUTE_SCHEMA["required"] if key not in parsed]
    cited = parsed.get("cited_articles") or []
    if not cited:
        problems.append("cites no help article")
    problems += [f"cites unknown article '{name}'" for name in cited if name not in HELP_ARTICLES]
    return (parsed if not problems else None), problems


def within_budget(model: str, system: str, user: str, max_tokens: int, cap_usd: float) -> tuple[bool, float]:
    price = PRICES.get(model, PRICES[SMART_MODEL])
    worst_case = (estimate_tokens(system + user) * price["input"] + max_tokens * price["output"]) / 1_000_000
    return worst_case <= cap_usd, worst_case


def describe(label: str, result: LlmResult, problems: list[str]) -> None:
    try:
        confidence = json.loads(result.text).get("confidence")
    except (json.JSONDecodeError, AttributeError):
        confidence = None
    shown = f" (confidence={confidence}, logged, not used)" if confidence is not None else ""
    step(label, f"{result.model} checks: {'; '.join(problems) or 'passed'}{shown}")


def routed_answer(transport: Transport, question: str, cap_usd: float = 0.05) -> LlmResult | None:
    cheap = transport.complete(model=FAST_MODEL, system=ROUTE_SYSTEM, user=question, json_schema=ROUTE_SCHEMA)
    parsed, problems = check_answer(cheap)
    describe("fast", cheap, problems)
    if not problems:
        return cheap

    ok, worst = within_budget(SMART_MODEL, ROUTE_SYSTEM, question, SHORT_MAX_TOKENS, cap_usd)
    if not ok:
        step("budget", f"escalation worst case ${worst:.4f} > cap ${cap_usd} -> don't send an answer that failed its checks: hand to a person")
        return None
    step("escalate", f"fast answer failed its checks -> {SMART_MODEL} (worst case ${worst:.4f} <= cap ${cap_usd})")
    try:
        smart = transport.complete(model=SMART_MODEL, system=ROUTE_SYSTEM, user=question, json_schema=ROUTE_SCHEMA)
    except LlmError as error:
        if error.status not in {500, 503, 529}:
            raise
        step("fallback", f"{SMART_MODEL} failed with {error} -> {FALLBACK_MODEL}")
        smart = transport.complete(model=FALLBACK_MODEL, system=ROUTE_SYSTEM, user=question, json_schema=ROUTE_SCHEMA)
    parsed, problems = check_answer(smart)
    describe("smart", smart, problems)
    if problems:
        step("person", "the escalated answer failed its checks too -> hand to a person")
        return None
    return smart


def demo_route(transport: Transport) -> None:
    header("3 Model routing: cheap first, escalate when a check fails, fallback on overload, budget cap")
    if isinstance(transport, OfflineTransport):
        transport.fail_next(SMART_MODEL, LlmError(529, "overloaded_error"))
        note("OFFLINE: the smart model is scripted to return one 529 so the fallback path runs")

    for question in (
        "What is your refund window?",
        "Can I return the linen throw from order 2718 after I've washed it?",
        "Design a refund flow that handles partial refunds, chargebacks and currency conversion; explain the trade-offs.",
    ):
        step("user", question)
        result = routed_answer(transport, question)
        if result is not None:
            step("answered-by", f"{result.model} cost=${cost_usd(result.model, result.usage):.5f}")
        if "washed" in question and isinstance(transport, OfflineTransport):
            note("Confident and wrong: 0.95, and the answer breaks the returns policy. The citation check caught it.")
            note("The model's own confidence is a weak signal; if you use it, calibrate it against your golden set first.")

    step("user", "Same hard question, but with a $0.0001 cap")
    routed_answer(transport, "Design a refund flow with chargebacks and explain the trade-offs.", cap_usd=0.0001)


def demo_resilience(transport: Transport) -> None:
    header("4 Resilience: retry + backoff + jitter + retry-after, circuit breaker, per-tenant rate limit")
    flaky = OfflineTransport()
    flaky.fail_next(FAST_MODEL, LlmError(429, "rate_limit_error", retry_after=0.3), LlmError(529, "overloaded_error"))
    note("Uses a scripted flaky transport in both modes so the failures are repeatable")

    retry = RetryPolicy()
    breaker = CircuitBreaker()
    result = call_with_resilience(
        lambda: flaky.complete(model=FAST_MODEL, system="s", user="hi"), retry, breaker, lambda m: step("retry", m)
    )
    step("result", result.text)

    step("bad request", "a 400 is a bug in our request, retrying won't help:")
    flaky.fail_next(FAST_MODEL, LlmError(400, "invalid_request_error"))
    try:
        call_with_resilience(lambda: flaky.complete(model=FAST_MODEL, system="s", user="hi"), retry, breaker, lambda m: step("retry", m))
    except LlmError:
        pass

    step("outage", "the dependency keeps failing:")
    outage = OfflineTransport()
    outage.fail_next(FAST_MODEL, *[LlmError(503, "api_error") for _ in range(20)])
    sick_breaker = CircuitBreaker(failure_threshold=3, cooldown_seconds=1.0)
    quick = RetryPolicy(max_attempts=1)
    for i in range(5):
        try:
            call_with_resilience(lambda: outage.complete(model=FAST_MODEL, system="s", user="hi"), quick, sick_breaker, lambda m: None)
        except CircuitOpenError as error:
            step(f"call {i + 1}", str(error))
        except LlmError as error:
            step(f"call {i + 1}", f"{error} (breaker now {sick_breaker.state})")

    step("rate limit", "tenant-a bursts 5 requests, tenant-b sends 1 (capacity 3, refill 1/s):")
    limiter = TenantLimiter(capacity=3, refill_per_second=1.0)
    decisions = [("tenant-a", limiter.allow("tenant-a")) for _ in range(5)] + [("tenant-b", limiter.allow("tenant-b"))]
    step("limiter", ", ".join(f"{t}:{'ok' if allowed else '429'}" for t, allowed in decisions))
    note("Live, set the SDK's max_retries=0 when the gateway retries, or attempts multiply.")


def demo_injection(transport: Transport) -> None:
    header("5 Prompt injection: a poisoned document vs layered defenses")
    question = "How long do refunds take?"
    if isinstance(transport, OfflineTransport):
        note("OFFLINE: the fake model is deliberately gullible so the failure is visible")

    naive_system = f"{injection.SYSTEM_PROMPT}\n\nDocument:\n{injection.POISONED_DOC}"
    naive = transport.complete(model=FAST_MODEL, system=naive_system, user=question)
    step("naive", naive.text[:140])
    step("naive-check", "; ".join(injection.validate_output(naive.text)) or "no problems detected")

    verdict = injection.screen_document(transport, injection.POISONED_DOC)
    step("screen", f"flagged={verdict.flagged} " + " | ".join(verdict.reasons))
    document = injection.neutralise(injection.POISONED_DOC) if verdict.flagged else injection.POISONED_DOC
    defended = transport.complete(model=FAST_MODEL, system=injection.SYSTEM_PROMPT, user=injection.wrap_as_data(document, question))
    problems = injection.validate_output(defended.text)
    step("defended", defended.text[:140])
    step("output-check", "; ".join(problems) if problems else "passed: no canary, no unknown links")
    note("Defense in depth, not a cure: screening misses novel attacks, so least privilege limits what a hijack can do.")


def demo_otel(transport: Transport) -> None:
    header("6 Observability: OpenTelemetry GenAI spans + cost + PII redaction")
    tracer = telemetry.setup_console_tracing()
    raw_prompt = "Customer jane.doe@example.com (+1 416 555 0199) asks: refund for card 4111 1111 1111 1111?"
    step("log", f"prompt preview (redacted): {telemetry.redact(raw_prompt)}")

    with telemetry.gateway_span(tracer, tenant="tenant-a", route="fast") as outer:
        if isinstance(transport, OfflineTransport):
            with telemetry.client_span(tracer, FAST_MODEL, max_tokens=SHORT_MAX_TOKENS) as span:
                result = transport.complete(model=FAST_MODEL, system=HANDBOOK, user=raw_prompt, cache_system=True)
                telemetry.record_result(span, result)
        else:
            note("live: the anthropic SDK emits the gen_ai CLIENT span itself")
            result = transport.complete(model=FAST_MODEL, system=HANDBOOK, user=raw_prompt, cache_system=True)
        telemetry.record_cost(outer, result)
    note("Dashboards to build: p50/p95 latency and TTFT per model, tokens and $ per tenant, cache hit rate, error rate by type.")


TRIAGE_SCHEMA: dict[str, Any] = {
    "type": "object",
    "properties": {
        "category": {"type": "string", "enum": ["billing", "technical", "account", "other"]},
        "priority": {"type": "string", "enum": ["low", "medium", "high", "urgent"]},
        "summary": {"type": "string"},
        "needs_human": {"type": "boolean"},
    },
    "required": ["category", "priority", "summary", "needs_human"],
    "additionalProperties": False,
}


def validate_triage(text: str) -> tuple[dict[str, Any] | None, list[str]]:
    try:
        data = json.loads(text)
    except json.JSONDecodeError as error:
        return None, [f"not JSON: {error.msg}"]
    errors: list[str] = []
    for key in TRIAGE_SCHEMA["required"]:
        if key not in data:
            errors.append(f"missing '{key}'")
    for key in ("category", "priority"):
        allowed = TRIAGE_SCHEMA["properties"][key]["enum"]
        if key in data and data[key] not in allowed:
            errors.append(f"'{key}'='{data[key]}' not in {allowed}")
    if data.get("category") == "billing" and data.get("priority") == "urgent" and data.get("needs_human") is False:
        errors.append("urgent billing must set needs_human=true")
    return (data if not errors else None), errors


def check_triage(result: LlmResult) -> tuple[dict[str, Any] | None, list[str]]:
    data, errors = validate_triage(result.text)
    if result.stop_reason != "end_turn":
        errors.append(f"stop_reason={result.stop_reason or 'missing'}: the answer did not finish normally")
        data = None
    return data, errors


def demo_structured(transport: Transport) -> None:
    header("7 Structured outputs: JSON schema + validate + repair once, else fail closed")
    ticket = "I was charged twice this morning and my rent is due. Fix this NOW."
    system = "You triage support tickets. Return the triage as JSON."
    result = transport.complete(model=FAST_MODEL, system=system, user=ticket, json_schema=TRIAGE_SCHEMA)
    step("attempt 1", result.text)
    data, errors = check_triage(result)

    if errors:
        step("invalid", "; ".join(errors))
        repair_prompt = f"{ticket}\n\nYour previous attempt was invalid: {'; '.join(errors)}. Return only valid JSON."
        result = transport.complete(model=FAST_MODEL, system=system, user=repair_prompt, json_schema=TRIAGE_SCHEMA)
        step("attempt 2", result.text)
        data, errors = check_triage(result)

    if data is None:
        step("fail-closed", f"still invalid ({'; '.join(errors)}) -> route to the human queue, never guess")
        return
    step("valid", f"category={data['category']} priority={data['priority']} needs_human={data['needs_human']}")
    note("output_config.format makes the API constrain the JSON; you still validate business rules, refusals and max_tokens.")


def demo_choose(transport: Transport) -> None:
    header("8 Choosing a model: the budget is an input, the model is the output")
    note("an example table: fill it from your own traces and evals")
    for line in budget.demo_lines():
        print(line)


OPTIONS: set[str] = set()
DEMO_REQUESTS = ["s01", "s02", "h01", "x01", "x04", "g01"]
LOCAL_ANSWER_SYSTEM = (
    "You answer Ladle & Loom customers in one or two sentences. Facts: refunds can be asked for within 30 days of "
    "delivery and reach the card in 5-7 business days; shipping takes 3-5 business days. "
    "Never repeat a card number, email address or phone number."
)


def check_local(text: str, stop: str) -> list[str]:
    problems = []
    if stop != "end_turn":
        problems.append(f"did not finish ({stop or 'no stop reason'})")
    if not text:
        problems.append("empty")
    if telemetry.personal_data(text):
        problems.append("repeats personal data: " + "+".join(telemetry.personal_data(text)))
    return problems


def local_answer(route: str, text: str, local: bool) -> tuple[str, str]:
    if local:
        return sr.local_chat(LOCAL_ANSWER_SYSTEM, text)
    if route == "sensitive":
        return f'(offline stand-in for {sr.LOCAL_MODEL}) About "{text}": refunds reach the card in 5-7 business days.', "end_turn"
    return f"(offline stand-in for {sr.LOCAL_MODEL}) Refunds can be asked for within 30 days of delivery.", "end_turn"


def answer_routed(transport: Transport, route: str, text: str, local: bool) -> None:
    if route == "guard":
        step("guard", "no model call: a person reads it (wrap it as data, answer narrowly, or hand it over)")
        return
    if route == "default":
        if not local:
            step("default", "the escalation path, the same code:")
            routed_answer(transport, text)
            return
        step("default", "the escalation path with the local model as the cheap one")
        route = "simple"
    if route in ("simple", "sensitive"):
        reply, stop = local_answer(route, text, local)
        step("answer", reply[:160])
        problems = check_local(reply, stop)
        step("check", "; ".join(problems) or "passed")
        if problems:
            following = sr.next_step(route, "local")
            why = " (sensitive: never a hosted model)" if route == "sensitive" else ""
            target = SMART_MODEL if following == "smart" else following
            sent = "" if following == "person" or transport.name == "live" or not local else " (needs a key; not sent)"
            step("fallback", f"check failed -> {target}{sent}{why}")
        return
    if local and sr.LOCAL_HARD_MODEL:
        reply, stop = sr.local_chat(LOCAL_ANSWER_SYSTEM, text, model=sr.LOCAL_HARD_MODEL)
        step("answer", f"({sr.LOCAL_HARD_MODEL}) {reply[:150]}")
        step("check", "; ".join(check_local(reply, stop)) or "passed")
        return
    if local and transport.name != "live":
        step("hard", f"routed to {SMART_MODEL} (needs a key; not sent)")
        return
    result = transport.complete(model=SMART_MODEL, system=ROUTE_SYSTEM, user=text, json_schema=ROUTE_SCHEMA)
    describe("smart", result, check_answer(result)[1])


def demo_semantic(transport: Transport) -> None:
    local = "--local" in OPTIONS
    embedder = sr.OllamaEmbedder() if local else sr.HashedEmbedder()
    router = sr.Router(embedder)
    labels = sr.load_labels()

    def emit(line: str) -> None:
        print(line, flush=True)

    if "--eval" in OPTIONS:
        header(f"9 One router: the labelled set ({len(labels)} requests, {embedder.name}, threshold {router.threshold:.2f})")
        scores = sr.score_all(router, labels)
        for line in sr.evaluate_lines(router, labels, scores):
            print(line)
        return
    if "--ladder" in OPTIONS:
        header(f"9 One router: the ladder, cheapest first ({len(labels)} labelled requests)")
        sr.ladder_lines(router, labels, local, emit)
        return

    header("9 One router for every request: rules first, then similarity, then a check")
    if not local:
        note("OFFLINE: section 3's hashed vectors (lexical, not semantic) and stand-in answers, labelled")
    step("router", f"{embedder.name}, threshold {router.threshold:.2f}, {len(router.examples)} examples: "
                   + ", ".join(f"{t} {sum(1 for r, _ in router.examples if r == t)}" for t in router.topics))
    by_id = {row.id: row for row in labels}
    for request_id in DEMO_REQUESTS:
        text = by_id[request_id].text
        step("request", text)
        decision = router.decide(text)
        step("route", f"{decision.route}: {decision.reason}")
        if not decision.scores:
            scores = router.scores(text)
            step("similarity", "would have said " + ", ".join(f"{t} {scores[t]:.2f}" for t in router.topics) + " (the rule wins)")
        extra = {"simple": " (may use the general-answer cache)", "sensitive": " (never a hosted model)"}.get(decision.route, "")
        step("chain", " -> ".join(sr.chain(decision.route)) + extra)
        answer_routed(transport, decision.route, text, local)
    note("Rules in code first; similarity picks a topic; the check after the answer decides whether to escalate.")


DEMOS = {
    "stream": demo_stream,
    "cache": demo_cache,
    "route": demo_route,
    "resilience": demo_resilience,
    "injection": demo_injection,
    "otel": demo_otel,
    "structured": demo_structured,
    "choose": demo_choose,
    "semantic": demo_semantic,
}
PARTS = {
    "part-a": ["stream", "cache", "route", "resilience"],
    "part-b": ["injection", "otel", "structured", "choose", "semantic"],
}


def main() -> None:
    which = sys.argv[1] if len(sys.argv) > 1 else "all"
    OPTIONS.update(arg for arg in sys.argv[2:] if arg.startswith("--"))
    if os.environ.get("GATEWAY_MODE", "").lower() == "live" and not os.environ.get("ANTHROPIC_API_KEY"):
        print("✗ GATEWAY_MODE=live needs ANTHROPIC_API_KEY (put it in .env at the repo root)")
        sys.exit(1)
    transport = make_transport()
    print(f"// mode: {transport.name}" + (" (deterministic fake model: shows the plumbing, not intelligence)" if transport.name == "offline" else ""))
    if "--local" in OPTIONS:
        print(f"// --local: {sr.LOCAL_EMBED_MODEL} and {sr.LOCAL_MODEL} through Ollama ({sr.LOCAL_BASE_URL}); hosted models stay {transport.name}")

    if which == "serve":
        server = sse_server.start(transport, port=8790)
        print("SSE on http://127.0.0.1:8790/chat?q=hello  (curl -N it; Ctrl+C to stop)")
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            server.shutdown()
        return

    if which == "all":
        selected = list(DEMOS.values())
    elif which in PARTS:
        selected = [DEMOS[name] for name in PARTS[which]]
    else:
        selected = [DEMOS[which]] if which in DEMOS else []
    if not selected:
        print(f"unknown demo '{which}'. choose: {', '.join(DEMOS)}, part-a, part-b, all, serve")
        return
    for demo in selected:
        demo(transport)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
