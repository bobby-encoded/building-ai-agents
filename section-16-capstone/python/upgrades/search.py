from __future__ import annotations

NOT_BUILT = ("Upgrade 1 (search) is not built yet. guide/upgrade-1-search.md says how; "
             "DESK_BUILD=reference runs the finished one.")


def vector_ranking(question: list[float], sections: list[list[float]]) -> list[int]:
    raise NotImplementedError(NOT_BUILT)


def fuse(rankings: list[list[int]]) -> list[int]:
    raise NotImplementedError(NOT_BUILT)


def rerank_by_key_words(wanted: set[str], candidates: list[tuple[int, set[str]]]) -> list[int]:
    raise NotImplementedError(NOT_BUILT)


def rerank_prompt(question: str, passages: list[tuple[str, str]]) -> str:
    raise NotImplementedError(NOT_BUILT)


def pick(reply: str, count: int) -> int:
    raise NotImplementedError(NOT_BUILT)
