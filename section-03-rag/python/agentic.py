from __future__ import annotations

import json
import re
from dataclasses import dataclass
from typing import Any, Callable

import section_one  # noqa: F401
from loop import CUT_OFF, REFUSED, execute
from models import Reply, ToolCall, Turn, Usage, estimate_tokens, prompt_text
from models import reply_text as reply_words
from tools import Tool

from answer import CITATION, NOT_FOUND, SYSTEM_PROMPT, extractive_from
from rewrite import in_shop_words
from search import Hit, SearchIndex, grade

MAX_SEARCHES = 2
MAX_TURNS = 4
MAX_PAUSES = 3
TOP_K = 5

AGENT_RULES = (" Use search_help_articles to find the right articles before you answer. If its grade says the results "
               "are weak, search once more with the words a help article would use (refund, return, exchange, parcel, "
               f"delivery, payment). You can search at most {MAX_SEARCHES} times per question.")

DESIGNS = {"once": "always retrieve once", "agent": "agent decides", "both": "retrieve once, may search again"}

DOCUMENT = re.compile(r'<document source="([^"]+)">\n(.*?)\n</document>', re.DOTALL)


def documents(index: SearchIndex, hits: list[Hit]) -> str:
    body = "\n".join(f'<document source="{index.chunks[i].source}">\n{index.chunks[i].text}\n</document>'
                     for i, _ in hits)
    return f"<documents>\n{body}\n</documents>"


class SearchTool:

    def __init__(self, index: SearchIndex) -> None:
        self.index, self.searches, self.seen = index, 0, []

    def run(self, args: dict[str, Any]) -> str:
        if self.searches >= MAX_SEARCHES:
            return (f"No search: the limit is {MAX_SEARCHES} per question. Answer from the articles you already have, "
                    f"or reply exactly: {NOT_FOUND}")
        self.searches += 1
        hits = self.index.search(args["query"], TOP_K)
        self.seen += [h for h in hits if h[0] not in {i for i, _ in self.seen}]
        good, why = grade(args["query"], self.index, hits)
        verdict = (f"Grade: good ({why} in the top article)." if good else
                   f"Grade: weak ({why} in the top article). Search again with the words a help article would use, "
                   f"or reply exactly: {NOT_FOUND}")
        return f"{documents(self.index, hits)}\n{verdict}"

    def tool(self) -> Tool:
        return Tool(
            name="search_help_articles",
            description="Search Ladle & Loom's help articles. Returns the 5 best sections with their sources, and a "
                        "grade saying whether the top one holds the query's key words.",
            schema={"type": "object",
                    "properties": {"query": {"type": "string", "description": "What to search for, ideally in a help "
                                                                              "article's words, e.g. 'refund timing card'."}},
                    "required": ["query"]},
            run=self.run)


@dataclass
class Outcome:
    answer: str
    searches: int
    calls: int
    tokens_in: int
    allowed: set[str]


def answer_question(model, question: str, index: SearchIndex, design: str,
                    log: Callable[[str], None] = lambda _: None) -> Outcome:
    calls, tokens = model.calls, model.usage.prompt
    search = SearchTool(index)
    if design == "once":
        hits = index.search(question, TOP_K)
        search.searches, search.seen = 1, hits
        answer = search_loop(model, SYSTEM_PROMPT, f"{documents(index, hits)}\n\nQuestion: {question}", [], log)
    else:
        first = f"Question: {question}"
        if design == "both":
            first = f"{search.run({'query': question})}\n\n{first}"
            log(f"  (code)    search_help_articles {json.dumps({'query': question})}")
            log(f"← result    {summary(first)}")
        answer = search_loop(model, SYSTEM_PROMPT + AGENT_RULES, first, [search.tool()], log)
    return Outcome(answer, search.searches, model.calls - calls, model.usage.prompt - tokens,
                   {index.chunks[i].source for i, _ in search.seen})


def search_loop(model, system: str, first: str, tools: list[Tool], log: Callable[[str], None]) -> str:
    history = [Turn("user", text=first)]
    by_name = {t.name: t for t in tools}
    turns = pauses = 0
    while turns < MAX_TURNS:
        reply: Reply = model.create(system, history, tools)
        history.append(Turn("assistant", reply=reply))
        match reply.stop_reason:
            case "tool_use":
                turns += 1
            case "end_turn" | "stop_sequence":
                return reply.text
            case "pause_turn":
                pauses += 1
                if pauses > MAX_PAUSES:
                    return "Stopped: the model paused too many times in a row."
                continue
            case "max_tokens" | "model_context_window_exceeded":
                return CUT_OFF
            case "refusal":
                return REFUSED
            case other:
                return f"Stopped: unexpected stop reason '{other}'."
        results = []
        for call in reply.tool_calls:
            log(f"→ tool_use  {call.name} {json.dumps(call.args, separators=(',', ':'))}")
            results.append(execute(by_name, call.name, call.id, call.args, lambda *_: True))
            log(f"← result    {'[error] ' + results[-1].output if results[-1].is_error else summary(results[-1].output)}")
        history.append(Turn("user", results=results))
    return f"Stopped after {MAX_TURNS} turns without a final answer."


def summary(result: str) -> str:
    found = DOCUMENT.findall(result)
    if not found:
        return result
    grade_line = next((line for line in result.splitlines() if line.startswith("Grade:")), "")
    return f"top {found[0][0]}. {grade_line.split(' Search again')[0]}"


class SearchingStandIn:

    label = "offline stand-in: scripted searcher, not a real model"

    def __init__(self) -> None:
        self.counter, self.calls, self.usage = 0, 0, Usage()

    def create(self, system: str, history: list[Turn], tools: list[Any]) -> Reply:
        reply = self._next(history, tools)
        reply.usage = Usage(estimate_tokens(prompt_text(system, history, tools)), estimate_tokens(reply_words(reply)))
        self.usage.add(reply.usage)
        self.calls += 1
        return reply

    def _next(self, history: list[Turn], tools: list[Any]) -> Reply:
        question = history[0].text.rsplit("Question: ", 1)[-1]
        queries = [c.args["query"] for t in history if t.reply for c in t.reply.tool_calls]
        read = [text for text in [history[0].text] + [r.output for t in history for r in t.results]
                if "<document " in text]
        if not read and tools:
            return self._search(question)
        latest = read[-1] if read else ""
        words = queries[-1] if queries else question
        if "Grade: weak" in latest:
            better = in_shop_words(question)
            if len(read) < MAX_SEARCHES and better != words:
                return self._search(better)
            return Reply(NOT_FOUND, [])
        return Reply(extractive_from(words, DOCUMENT.findall(latest)), [])

    def _search(self, query: str) -> Reply:
        self.counter += 1
        return Reply("", [ToolCall(f"toolu_offline_{self.counter}", "search_help_articles", {"query": query})])


CARD_QUESTION = "How many days until a refund shows up on my card?"


def card_timing(answer: str) -> str:
    text = " ".join(CITATION.sub("", answer).lower().split()).strip("- .")
    if re.fullmatch(r"(?:a card refund reaches your account(?: in)?|card refunds take) "
                    r"5(?:-|–| to )7 business days after (?:we issue it|issue)", text):
        return "pass"
    if re.fullmatch(r"(?:a card refund arrives within|card refunds take) 24 hours", text):
        return "fail"
    return "review"


def outcome_kind(answer: str, expected: list[str], allowed: set[str]) -> str:
    cited = CITATION.findall(answer)
    if answer.strip() == NOT_FOUND:
        return "idk" if expected else "right"
    if not cited or any(source not in allowed for source in cited):
        return "wrong"
    return "right" if any(source in expected for source in cited) else "wrong"


def compare_designs(model, label: str, index: SearchIndex, golden: list[tuple[str, list[str]]],
                    held_out: list[tuple[str, list[str]]], log: Callable[[str], None] = print) -> None:
    questions = golden + held_out
    log(f"Retrieval as a tool: {len(questions)} golden questions ({len(golden)} dev + {len(held_out)} held out), "
        f"top {TOP_K} per search")
    log(f"Model:    {label}\n")
    idk = "I don't know"
    log(f"{'design':<33} {'match':>7} {idk:>14} {'miss':>7} {'searches':>10} {'model calls':>13} {'tokens in':>11}")
    best, held_line = None, []
    timings = []
    for design, name in DESIGNS.items():
        counts = {"right": 0, "idk": 0, "wrong": 0}
        searches = calls = tokens = held_right = 0
        for n, (question, expected) in enumerate(questions):
            out = answer_question(model, question, index, design)
            kind = outcome_kind(out.answer, expected, out.allowed)
            if question == CARD_QUESTION:
                timings.append(f"{name}: {card_timing(out.answer)}")
            counts[kind] += 1
            held_right += kind == "right" and n >= len(golden)
            searches, calls, tokens = searches + out.searches, calls + out.calls, tokens + out.tokens_in
        log(f"{name:<33} {f'{counts['right']}/{len(questions)}':>7} {counts['idk']:>14} {counts['wrong']:>7} "
            f"{searches:>10} {calls:>13} {tokens:>11,}")
        held_line.append(f"{name} {held_right}/{len(held_out)}")
        if best is None or (counts["right"], -calls) > best[0]:
            best = ((counts["right"], -calls), name)
    if timings:
        log("Card timing (separate from source or refusal matches): " + "; ".join(timings))
    log(f"\nMatches on the {len(held_out)} held-out questions: {'; '.join(held_line)}")
    log(f"Most source or refusal matches, breaking ties by calls: {best[1]}")
    if isinstance(model, SearchingStandIn):
        log("Plumbing only: the searcher is scripted, so this table checks the wiring, not which design is better.")
