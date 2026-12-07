from __future__ import annotations

import re
from collections.abc import Iterator
from contextlib import contextmanager

from opentelemetry import trace
from opentelemetry.sdk.trace import ReadableSpan, TracerProvider
from opentelemetry.sdk.trace.export import ConsoleSpanExporter, SimpleSpanProcessor
from opentelemetry.trace import Span, SpanKind

from llm import LlmResult, cost_usd

_EMAIL = re.compile(r"[\w.+-]+@[\w-]+\.[\w.]+")
_CARD = re.compile(r"\b(?:\d[ -]?){13,16}\b")
_PHONE = re.compile(r"\+?\d[\d ()-]{8,}\d")


def redact(text: str) -> str:
    text = _EMAIL.sub("[email]", text)
    text = _CARD.sub("[card]", text)
    return _PHONE.sub("[phone]", text)


def personal_data(text: str) -> list[str]:
    found = []
    for kind, pattern in (("email", _EMAIL), ("card", _CARD), ("phone", _PHONE)):
        if pattern.search(text):
            found.append(kind)
            text = pattern.sub(f"[{kind}]", text)
    return found


def _one_line(span: ReadableSpan) -> str:
    attributes = ", ".join(f"{key}={value}" for key, value in (span.attributes or {}).items())
    duration_ms = ((span.end_time or 0) - (span.start_time or 0)) / 1_000_000
    return f"  [span] {span.name} ({span.kind.name}, {duration_ms:.1f} ms) {attributes}\n"


_configured = False


def setup_console_tracing() -> trace.Tracer:
    global _configured
    if not _configured:
        provider = TracerProvider()
        provider.add_span_processor(SimpleSpanProcessor(ConsoleSpanExporter(formatter=_one_line)))
        trace.set_tracer_provider(provider)
        _configured = True
    return trace.get_tracer("llm-gateway")


@contextmanager
def gateway_span(tracer: trace.Tracer, tenant: str, route: str) -> Iterator[Span]:
    with tracer.start_as_current_span("llm_gateway.request", kind=SpanKind.INTERNAL) as span:
        span.set_attribute("app.tenant.id", tenant)
        span.set_attribute("app.route.decision", route)
        yield span


@contextmanager
def client_span(tracer: trace.Tracer, model: str, max_tokens: int) -> Iterator[Span]:
    with tracer.start_as_current_span(f"chat {model}", kind=SpanKind.CLIENT) as span:
        span.set_attribute("gen_ai.operation.name", "chat")
        span.set_attribute("gen_ai.provider.name", "anthropic")
        span.set_attribute("gen_ai.request.model", model)
        span.set_attribute("gen_ai.request.max_tokens", max_tokens)
        yield span


def record_result(span: Span, result: LlmResult) -> None:
    usage = result.usage
    span.set_attribute("gen_ai.response.model", result.model)
    span.set_attribute("gen_ai.response.id", result.response_id)
    span.set_attribute("gen_ai.response.finish_reasons", [result.stop_reason])
    span.set_attribute("gen_ai.usage.input_tokens", usage.total_input())
    span.set_attribute("gen_ai.usage.output_tokens", usage.output_tokens)
    if usage.cache_read_input_tokens:
        span.set_attribute("gen_ai.usage.cache_read.input_tokens", usage.cache_read_input_tokens)
    if usage.cache_creation_input_tokens:
        span.set_attribute("gen_ai.usage.cache_write.input_tokens", usage.cache_creation_input_tokens)


def record_cost(span: Span, result: LlmResult) -> None:
    span.set_attribute("app.cost.usd", round(cost_usd(result.model, result.usage), 6))
