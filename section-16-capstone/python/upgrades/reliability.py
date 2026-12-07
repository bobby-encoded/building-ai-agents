from __future__ import annotations

import time

NOT_BUILT = ("Upgrade 2 (reliability) is not built yet. guide/upgrade-2-reliability.md says how; "
             "DESK_BUILD=reference runs the finished one.")


def progress(event: dict) -> str | None:
    raise NotImplementedError(NOT_BUILT)


def sse(event: str, data: dict) -> str:
    raise NotImplementedError(NOT_BUILT)


def sentences(reply: str) -> list[str]:
    raise NotImplementedError(NOT_BUILT)


class CircuitBreaker:

    def __init__(self, threshold: int = 3, cooldown: float = 30.0, clock=time.monotonic) -> None:
        raise NotImplementedError(NOT_BUILT)

    def allow(self) -> bool:
        raise NotImplementedError(NOT_BUILT)

    def succeeded(self) -> None:
        raise NotImplementedError(NOT_BUILT)

    def failed(self) -> None:
        raise NotImplementedError(NOT_BUILT)


class Fallback:

    def __init__(self, primary, backup, breaker: CircuitBreaker) -> None:
        raise NotImplementedError(NOT_BUILT)

    def next(self, system: str, messages: list[dict], tools: list):
        raise NotImplementedError(NOT_BUILT)
