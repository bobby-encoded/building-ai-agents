from __future__ import annotations

import random
import time
from collections.abc import Callable
from dataclasses import dataclass, field
from typing import TypeVar

from llm import LlmError

T = TypeVar("T")


@dataclass
class RetryPolicy:
    max_attempts: int = 4
    base_delay: float = 0.2
    max_delay: float = 2.0
    rng: random.Random = field(default_factory=lambda: random.Random(7))

    def delay_for(self, attempt: int, error: LlmError) -> float:
        ceiling = min(self.max_delay, self.base_delay * (2 ** attempt))
        jittered = self.rng.uniform(0, ceiling)
        if error.retry_after is not None:
            return max(jittered, error.retry_after)
        return jittered


class CircuitOpenError(Exception):
    pass


@dataclass
class CircuitBreaker:
    """Closed -> (N consecutive failures) -> Open -> (cooldown) -> Half-open -> one trial call."""

    failure_threshold: int = 3
    cooldown_seconds: float = 1.0
    state: str = "closed"
    failures: int = 0
    opened_at: float = 0.0

    def before_call(self) -> None:
        if self.state == "open":
            if time.monotonic() - self.opened_at >= self.cooldown_seconds:
                self.state = "half-open"
                return
            raise CircuitOpenError("circuit open: failing fast instead of calling a sick dependency")

    def on_success(self) -> None:
        self.state = "closed"
        self.failures = 0

    def on_failure(self) -> None:
        self.failures += 1
        if self.state == "half-open" or self.failures >= self.failure_threshold:
            self.state = "open"
            self.opened_at = time.monotonic()


def call_with_resilience(
    operation: Callable[[], T],
    retry: RetryPolicy,
    breaker: CircuitBreaker,
    log: Callable[[str], None],
) -> T:
    last_error: LlmError | None = None
    for attempt in range(retry.max_attempts):
        breaker.before_call()
        try:
            result = operation()
        except LlmError as error:
            breaker.on_failure()
            last_error = error
            if not error.retryable:
                log(f"attempt {attempt + 1}: {error} -> not retryable, fail fast")
                raise
            if attempt == retry.max_attempts - 1:
                break
            delay = retry.delay_for(attempt, error)
            log(f"attempt {attempt + 1}: {error} -> retry in {delay:.2f}s (breaker {breaker.state})")
            time.sleep(delay)
            continue
        breaker.on_success()
        log(f"attempt {attempt + 1}: ok")
        return result

    assert last_error is not None
    raise last_error


@dataclass
class TokenBucket:
    """capacity = allowed burst; refill_per_second = sustained rate."""

    capacity: float
    refill_per_second: float
    tokens: float = -1.0
    updated: float = field(default_factory=time.monotonic)

    def __post_init__(self) -> None:
        if self.tokens < 0:
            self.tokens = self.capacity

    def try_take(self, cost: float = 1.0) -> bool:
        now = time.monotonic()
        self.tokens = min(self.capacity, self.tokens + (now - self.updated) * self.refill_per_second)
        self.updated = now
        if self.tokens >= cost:
            self.tokens -= cost
            return True
        return False


@dataclass
class TenantLimiter:
    """One bucket per tenant so a noisy tenant can't spend everyone's provider quota."""

    capacity: float = 3
    refill_per_second: float = 1.0
    buckets: dict[str, TokenBucket] = field(default_factory=dict)

    def allow(self, tenant: str, cost: float = 1.0) -> bool:
        bucket = self.buckets.setdefault(tenant, TokenBucket(self.capacity, self.refill_per_second))
        return bucket.try_take(cost)
