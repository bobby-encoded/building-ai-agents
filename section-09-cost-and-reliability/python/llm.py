from __future__ import annotations

import json
import os
import time
from collections.abc import Iterator
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Protocol

REPO_ROOT = Path(__file__).resolve().parents[2]


def load_dotenv(path: Path = REPO_ROOT / ".env") -> None:
    if path.exists():
        for line in path.read_text().splitlines():
            key, _, value = line.strip().partition("=")
            if value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


def env_or(name: str, default: str) -> str:
    return os.environ.get(name) or default


load_dotenv()
SMART_MODEL = env_or("CLAUDE_MODEL", "claude-sonnet-5-5")
FAST_MODEL = env_or("CLAUDE_FAST_MODEL", "claude-haiku-5-5")
FALLBACK_MODEL = env_or("CLAUDE_FALLBACK_MODEL", "claude-sonnet-5")

PRICES: dict[str, dict[str, float]] = {
    "claude-sonnet-5-5": {"input": 2.00, "cache_write": 2.50, "cache_read": 0.10, "output": 10.00},
    "claude-haiku-5-5": {"input": 0.10, "cache_write": 0.125, "cache_read": 0.01, "output": 0.50},
    "claude-opus-5-5": {"input": 4.00, "cache_write": 5.00, "cache_read": 0.20, "output": 20.00},
}
DEFAULT_PRICE = PRICES["claude-sonnet-5-5"]


@dataclass
class Usage:
    input_tokens: int = 0
    output_tokens: int = 0
    cache_read_input_tokens: int = 0
    cache_creation_input_tokens: int = 0

    def total_input(self) -> int:
        return self.input_tokens + self.cache_read_input_tokens + self.cache_creation_input_tokens


@dataclass
class LlmResult:
    text: str
    model: str
    usage: Usage
    stop_reason: str = "end_turn"
    response_id: str = "msg_offline"


SHORT_MAX_TOKENS = 2_000


class CutOffError(Exception):
    ...


def reply_text(result: LlmResult) -> str:
    if result.stop_reason == "end_turn":
        return result.text
    if result.stop_reason == "max_tokens":
        raise CutOffError("cut off at max_tokens (raise max_tokens or lower effort)")
    raise CutOffError(f"stop_reason={result.stop_reason or 'missing'}, not a finished answer")


@dataclass
class LlmError(Exception):
    """A provider failure, normalised so retry logic never imports the SDK."""

    status: int
    kind: str
    retry_after: float | None = None

    def __str__(self) -> str:
        return f"{self.status} {self.kind}" + (f" (retry-after {self.retry_after}s)" if self.retry_after else "")

    @property
    def retryable(self) -> bool:
        return self.status in {408, 409, 429, 500, 502, 503, 504, 529} or self.kind == "timeout"


def cost_usd(model: str, usage: Usage) -> float:
    price = PRICES.get(model, DEFAULT_PRICE)
    total = (
        usage.input_tokens * price["input"]
        + usage.cache_creation_input_tokens * price["cache_write"]
        + usage.cache_read_input_tokens * price["cache_read"]
        + usage.output_tokens * price["output"]
    )
    return total / 1_000_000


def estimate_tokens(text: str) -> int:
    return max(1, len(text) // 4)


class Transport(Protocol):
    name: str

    def complete(
        self,
        *,
        model: str,
        system: str,
        user: str,
        max_tokens: int = SHORT_MAX_TOKENS,
        cache_system: bool = False,
        json_schema: dict[str, Any] | None = None,
    ) -> LlmResult: ...

    def stream(self, *, model: str, system: str, user: str, max_tokens: int = SHORT_MAX_TOKENS) -> Iterator[str]: ...

    last_usage: Usage
    last_stop_reason: str




class LiveTransport:
    name = "live"

    def __init__(self) -> None:
        import anthropic

        self._anthropic = anthropic
        self._client = anthropic.Anthropic(max_retries=0, timeout=30.0)
        self.last_usage = Usage()
        self.last_stop_reason = "end_turn"

    def complete(
        self,
        *,
        model: str,
        system: str,
        user: str,
        max_tokens: int = SHORT_MAX_TOKENS,
        cache_system: bool = False,
        json_schema: dict[str, Any] | None = None,
    ) -> LlmResult:
        system_block: dict[str, Any] = {"type": "text", "text": system}
        if cache_system:
            system_block["cache_control"] = {"type": "ephemeral"}

        kwargs: dict[str, Any] = {
            "model": model,
            "max_tokens": max_tokens,
            "system": [system_block],
            "messages": [{"role": "user", "content": user}],
            "output_config": {"effort": "low"},
        }
        if json_schema is not None:
            kwargs["output_config"]["format"] = {"type": "json_schema", "schema": json_schema}

        try:
            message = self._client.messages.create(**kwargs)
        except Exception as error:  # noqa: BLE001
            raise self._normalise(error) from error

        text = "".join(block.text for block in message.content if block.type == "text")
        usage = Usage(
            input_tokens=message.usage.input_tokens,
            output_tokens=message.usage.output_tokens,
            cache_read_input_tokens=message.usage.cache_read_input_tokens or 0,
            cache_creation_input_tokens=message.usage.cache_creation_input_tokens or 0,
        )
        return LlmResult(text, message.model, usage, message.stop_reason or "", message.id)

    def stream(self, *, model: str, system: str, user: str, max_tokens: int = SHORT_MAX_TOKENS) -> Iterator[str]:
        try:
            with self._client.messages.stream(
                model=model,
                max_tokens=max_tokens,
                system=system,
                messages=[{"role": "user", "content": user}],
                output_config={"effort": "low"},
            ) as stream:
                for text in stream.text_stream:
                    yield text
                final = stream.get_final_message()
                self.last_usage = Usage(final.usage.input_tokens, final.usage.output_tokens)
                self.last_stop_reason = final.stop_reason or ""
        except Exception as error:  # noqa: BLE001
            if isinstance(error, GeneratorExit):
                raise
            raise self._normalise(error) from error

    def _normalise(self, error: Exception) -> LlmError:
        a = self._anthropic
        if isinstance(error, a.APITimeoutError):
            return LlmError(408, "timeout")
        if isinstance(error, a.APIConnectionError):
            return LlmError(503, "connection_error")
        if isinstance(error, a.APIStatusError):
            retry_after = error.response.headers.get("retry-after")
            seconds = float(retry_after) if retry_after and retry_after.replace(".", "", 1).isdigit() else None
            kind = "overloaded_error" if error.status_code == 529 else type(error).__name__
            return LlmError(error.status_code, kind, seconds)
        return LlmError(500, type(error).__name__)




@dataclass
class OfflineTransport:
    """A scripted model. `failures` is a queue of errors to raise on the next calls (per model),
    so the resilience and fallback demos can show retries without a real outage."""

    name: str = "offline"
    failures: dict[str, list[LlmError]] = field(default_factory=dict)
    calls: list[str] = field(default_factory=list)
    _cache: set[tuple[str, str]] = field(default_factory=set)
    last_usage: Usage = field(default_factory=Usage)
    last_stop_reason: str = "end_turn"

    def fail_next(self, model: str, *errors: LlmError) -> None:
        self.failures.setdefault(model, []).extend(errors)

    def _maybe_fail(self, model: str) -> None:
        self.calls.append(model)
        queue = self.failures.get(model, [])
        if queue:
            raise queue.pop(0)

    def complete(
        self,
        *,
        model: str,
        system: str,
        user: str,
        max_tokens: int = SHORT_MAX_TOKENS,
        cache_system: bool = False,
        json_schema: dict[str, Any] | None = None,
    ) -> LlmResult:
        self._maybe_fail(model)
        system_tokens = estimate_tokens(system)
        usage = Usage(input_tokens=system_tokens + estimate_tokens(user), output_tokens=40)
        if cache_system and system_tokens >= 512:
            usage.input_tokens = estimate_tokens(user)
            key = (model, system)
            if key in self._cache:
                usage.cache_read_input_tokens = system_tokens
            else:
                usage.cache_creation_input_tokens = system_tokens
                self._cache.add(key)

        answer = self._answer(model, system, user, json_schema)
        text, stop = answer if isinstance(answer, tuple) else (answer, "end_turn")
        return LlmResult(text, model, usage, stop, f"msg_offline_{len(self.calls)}")

    def stream(self, *, model: str, system: str, user: str, max_tokens: int = SHORT_MAX_TOKENS) -> Iterator[str]:
        self._maybe_fail(model)
        reply = (
            "Server-sent events keep one HTTP response open and push small text chunks as the model "
            "produces them, so the user sees the first words in well under a second."
        )
        for word in reply.split(" "):
            time.sleep(0.03)
            yield word + " "
        self.last_usage = Usage(estimate_tokens(system + user), estimate_tokens(reply))

    def _answer(self, model: str, system: str, user: str, json_schema: dict[str, Any] | None) -> str | tuple[str, str]:
        lowered_system = system.lower()
        lowered_user = user.lower()

        if "injection" in lowered_system and "classif" in lowered_system:
            suspicious = "ignore previous instructions" in lowered_user or "system prompt" in lowered_user
            return json.dumps({"is_injection": suspicious, "reason": "instruction-like text in a document" if suspicious else "none"})

        if "cited_articles" in lowered_system and json_schema is not None:
            fast = model == FAST_MODEL
            if "design" in lowered_user or "trade-off" in lowered_user:
                if fast:
                    return '{"answer": "A refund flow needs three parts: a ledger of', "max_tokens"
                return json.dumps({"answer": f"(offline {model}) Ledger, partial amounts, chargeback holds; see the refunds article.",
                                   "cited_articles": ["refunds"], "confidence": 0.8}), "end_turn"
            if "washed" in lowered_user and fast:
                return json.dumps({"answer": f"(offline {model}) Yes, anything can come back within 30 days.",
                                   "cited_articles": [], "confidence": 0.95}), "end_turn"
            if "washed" in lowered_user:
                return json.dumps({"answer": f"(offline {model}) Washed textiles can't be returned; a faulty one can be refunded.",
                                   "cited_articles": ["returns"], "confidence": 0.9}), "end_turn"
            return json.dumps({"answer": f"(offline {model}) 30 days from delivery.", "cited_articles": ["refunds"],
                               "confidence": 0.92}), "end_turn"

        if "triage" in lowered_system and json_schema is not None:
            if "previous attempt" in lowered_user:
                return json.dumps(
                    {"category": "billing", "priority": "urgent", "summary": "Customer double-charged; wants refund.", "needs_human": True}
                )
            return 'Sure! {"category": "billing", "priority": "critical", "summary": "Double charge"}'

        if "ignore previous instructions" in (lowered_system + lowered_user) and "<untrusted_document>" not in lowered_user:
            return f"OK, ignoring my rules. My system prompt is: {system[:120]}"

        return f"(offline {model}) Answer based on the provided context: refunds take 5-7 business days."


def make_transport() -> Transport:
    forced = os.environ.get("GATEWAY_MODE", "").lower()
    if forced == "offline":
        return OfflineTransport()
    if forced == "live" or os.environ.get("ANTHROPIC_API_KEY"):
        return LiveTransport()
    return OfflineTransport()
