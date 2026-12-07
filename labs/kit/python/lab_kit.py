from __future__ import annotations

import importlib.util
import os
import sys
from contextlib import contextmanager
from dataclasses import dataclass
from pathlib import Path
from types import ModuleType
from typing import Any, Iterator

ROOT = Path(__file__).resolve().parents[3]


def _load(unique: str, section: str, file: str, uses: dict[str, ModuleType] | None = None) -> ModuleType:
    spec = importlib.util.spec_from_file_location(unique, ROOT / section / "python" / file)
    module = importlib.util.module_from_spec(spec)
    sys.modules[unique] = module
    with _plain(uses or {}):
        spec.loader.exec_module(module)
    return module


@contextmanager
def _plain(uses: dict[str, ModuleType]) -> Iterator[None]:
    """Give section modules their plain names for a moment (a section's code may import one when it runs), then
    put back whatever was there, so two sections never see each other's sut.py or models.py."""
    saved = {name: sys.modules.get(name) for name in uses}
    sys.modules.update(uses)
    try:
        yield
    finally:
        for name, old in saved.items():
            if old is None:
                sys.modules.pop(name, None)
            else:
                sys.modules[name] = old


s09_llm = _load("s09_llm", "section-09-cost-and-reliability", "llm.py")

s05_graders = _load("s05_graders", "section-05-evals", "graders.py")
s05_judge = _load("s05_judge", "section-05-evals", "judge.py")
s05_sut = _load("s05_sut", "section-05-evals", "sut.py")
s05_analysis = _load("s05_analysis", "section-05-evals", "analysis.py", {"sut": s05_sut})
S05 = {"graders": s05_graders, "judge": s05_judge, "sut": s05_sut, "analysis": s05_analysis}
s05_evals = _load("s05_evals", "section-05-evals", "evals.py", S05)

s01_models = _load("s01_models", "section-01-checks-in-code", "models.py")
s01_local = _load("s01_local_model", "section-01-checks-in-code", "local_model.py", {"models": s01_models})

s03_ingest = _load("s03_ingest", "section-03-rag", "ingest.py")
s03_embed = _load("s03_embed", "section-03-rag", "embed.py")
S03 = {"ingest": s03_ingest, "embed": s03_embed}
S03["search"] = s03_search = _load("s03_search", "section-03-rag", "search.py", S03)
S03["answer"] = s03_answer = _load("s03_answer", "section-03-rag", "answer.py", S03)
S03["rewrite"] = s03_rewrite = _load("s03_rewrite", "section-03-rag", "rewrite.py", S03)
s03_evaluate = _load("s03_evaluate", "section-03-rag", "evaluate.py", S03)



def load_env(path: Path = ROOT / ".env") -> None:
    s09_llm.load_dotenv(path)


def mode(argv: list[str]) -> str:
    return "local" if "--local" in argv else "live" if "--live" in argv else "offline"


def mode_line(kind: str) -> str:
    return {"offline": "mode: offline stand-in", "local": f"mode: local model: {model(kind).name}",
            "live": f"mode: live: {model(kind).name}"}[kind]


def check(kind: str) -> str:
    if kind == "local":
        return s01_local.available()
    if kind == "live" and not os.environ.get("ANTHROPIC_API_KEY"):
        return "--live needs ANTHROPIC_API_KEY (in the repo-root .env), or use --local for a local model"
    return ""



def golden() -> list[dict[str, Any]]:
    return s05_evals.read_jsonl("golden.jsonl")


def tickets() -> list[dict[str, Any]]:
    return s05_evals.read_jsonl("tickets.jsonl")


def rag_golden(split: str | None = None) -> list[tuple[str, list[str]]]:
    return s03_evaluate.load_golden(ROOT / "section-03-rag" / "golden.json", split)



@dataclass
class Answer:
    text: str
    input_tokens: int
    output_tokens: int
    stop: str


class Model:
    def __init__(self, kind: str) -> None:
        self.kind = kind
        self.name = {"offline": "offline stand-in", "local": s01_local.MODEL,
                     "live": s09_llm.env_or("CLAUDE_FAST_MODEL", "claude-haiku-5-5")}[kind]

    def ask(self, system: str, user: str) -> Answer:
        if self.kind == "local":
            reply = s01_local.LocalModel().create(system, [s01_models.Turn("user", user)], [])
            return Answer(reply.text, reply.usage.input_tokens, reply.usage.output_tokens, reply.stop_reason)
        with _plain(S05):
            if self.kind == "live":
                return Answer(*s05_sut.ask_claude_counted(system, user, fast=True), "end_turn")
            text = s05_sut.offline_triage(user, "v1")
        return Answer(text, s05_sut.estimate_tokens(system + user), s05_sut.estimate_tokens(text), "end_turn")


def model(kind: str) -> Model:
    return Model(kind)



def _live(kind: str) -> bool:
    s05_sut.MODEL_SOURCE = "local" if kind == "local" else "claude"
    return kind != "offline"


def grade(case: dict[str, Any], kind: str, trial: int = 0, version: str = "v1") -> list[Any]:
    with _plain(S05):
        return s05_evals.grade(case, version, _live(kind), trial)


def repeat(kind: str, n: int, version: str = "v1") -> list[dict[str, Any]]:
    with _plain(S05):
        return s05_evals.repeated(version, _live(kind), n, 0.0)


def describe(runs: list[dict[str, Any]]) -> str:
    return s05_evals.describe(runs)


def bootstrap(passes: list[int], repeats: int) -> tuple[int, int]:
    return s05_evals.bootstrap(passes, repeats)


def percent(part: int, whole: int) -> int:
    return s05_evals.percent(part, whole)



def cost(model_name: str, input_tokens: int, output_tokens: int) -> float:
    return s09_llm.cost_usd(model_name, s09_llm.Usage(input_tokens, output_tokens))



def table(columns: list[str], rows: list[list[Any]]) -> list[str]:
    cells = [list(columns)] + [[str(c) for c in row] for row in rows]
    widths = [max(len(row[i]) for row in cells) for i in range(len(columns))]

    def line(row: list[str]) -> str:
        return ("  " + "  ".join(c.ljust(w) if i == 0 else c.rjust(w) for i, (c, w) in enumerate(zip(row, widths)))).rstrip()
    return [line(cells[0]), line(["-" * w for w in widths])] + [line(row) for row in cells[1:]]

