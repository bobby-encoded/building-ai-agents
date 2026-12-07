from __future__ import annotations

from dataclasses import dataclass

from models import Usage


@dataclass(frozen=True)
class Price:
    input: float
    cache_write: float
    cache_read: float
    output: float


PRICES = {
    "claude-sonnet-5-5": Price(2.00, 2.50, 0.10, 10.00),
    "claude-haiku-5-5": Price(0.10, 0.125, 0.01, 0.50),
    "claude-opus-5-5": Price(4.00, 5.00, 0.20, 20.00),
}
PRICED_AS = "claude-sonnet-5-5"
MIN_CACHEABLE = 512
HANDBOOK_TOKENS = 3_000


def cost_usd(usage: Usage, model: str = PRICED_AS) -> float:
    p = PRICES.get(model, PRICES[PRICED_AS])
    return (usage.input_tokens * p.input + usage.cache_write * p.cache_write + usage.cache_read * p.cache_read
            + usage.output_tokens * p.output) / 1_000_000


def with_cache(calls: list[Usage]) -> list[Usage]:
    priced, cached = [], 0
    for call in calls:
        prompt = call.prompt
        if prompt < MIN_CACHEABLE:
            priced.append(Usage(prompt, call.output_tokens))
            continue
        priced.append(Usage(0, call.output_tokens, cache_read=cached, cache_write=prompt - cached))
        cached = prompt
    return priced


def plus_handbook(calls: list[Usage]) -> list[Usage]:
    return [Usage(c.prompt + HANDBOOK_TOKENS, c.output_tokens) for c in calls]


def caching_table(calls: list[Usage], say=print) -> tuple[float, float]:
    say(f"  {'call':<6}{'prompt tokens':>14}{'no cache':>12}{'cached':>12}")
    cached = with_cache(calls)
    for n, (plain, hit) in enumerate(zip(calls, cached), 1):
        say(f"  {n:<6}{plain.prompt:>14,}{f'${cost_usd(plain):.5f}':>12}{f'${cost_usd(hit):.5f}':>12}")
    before, after = sum(map(cost_usd, calls)), sum(map(cost_usd, cached))
    say(f"  {'ticket':<6}{'':>14}{f'${before:.5f}':>12}{f'${after:.5f}':>12}")
    return before, after
