from __future__ import annotations

import datetime
import json
import os
from pathlib import Path
from typing import Any

import sut

DATA = Path(__file__).resolve().parents[1] / "data"


def read_jsonl(name: str) -> list[dict[str, Any]]:
    path = DATA / name
    if not path.exists():
        return []
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines() if line.strip()]


def percent(part: int, whole: int) -> int:
    return (part * 100 + whole // 2) // whole if whole else 0



def run_one(ticket: dict[str, Any], version: str, model: str, date: str) -> dict[str, Any]:
    triage = sut.triage(ticket["text"], version, live=True)
    parsed = triage.parsed or {}
    agent = sut.agent(ticket["text"], version, live=True)
    return {"run_id": ticket["id"], "model": model, "date": date, "sut": version, "ticket": ticket["text"],
            "label": str(parsed.get("label", "")), "priority": str(parsed.get("priority", "")),
            "reply": str(parsed.get("reply", "")),
            "triage_problem": triage.error or ("" if triage.parsed else f"not JSON: {triage.raw[:200]}"),
            "tools": agent.trajectory, "answer": agent.final, "stop": agent.stop}


def run_all(version: str, out_name: str, limit: int = 0, resume: bool = False) -> int:
    tickets = read_jsonl("tickets.jsonl")[: limit or None]
    done = {r["run_id"] for r in read_jsonl(out_name)} if resume else set()
    tickets = [t for t in tickets if t["id"] not in done]
    model = sut.LOCAL_MODEL if sut.MODEL_SOURCE == "local" else (os.environ.get("CLAUDE_MODEL") or "claude-sonnet-5-5")
    date = datetime.date.today().isoformat()
    out = DATA / out_name
    if not resume:
        out.write_text("", encoding="utf-8")
    print(f"Running {len(tickets)} tickets · sut {version} · {model} · writing data/{out_name}\n", flush=True)
    for ticket in tickets:
        run = run_one(ticket, version, model, date)
        with out.open("a", encoding="utf-8") as f:
            f.write(json.dumps(run, ensure_ascii=False) + "\n")
        tools = " ".join(s["tool"] for s in run["tools"]) or "no tools"
        print(f"  {run['run_id']}  {run['label'] or '?':<9} {run['priority'] or '?':<6} {run['stop']:<10} {tools}", flush=True)
    print(f"\n  {len(tickets)} runs in data/{out_name}. Now read them: analyse read t01 --runs {out_name}")
    return len(tickets)



def value(v: Any) -> str:
    return json.dumps(v, ensure_ascii=False)


def indent(text: str, pad: str) -> str:
    return ("\n" + pad).join(text.split("\n"))


def read_run(runs: list[dict[str, Any]], run_id: str, name: str = "runs.jsonl") -> list[str]:
    run = next((r for r in runs if r["run_id"] == run_id), None)
    if run is None:
        ids = f"{runs[0]['run_id']} to {runs[-1]['run_id']}" if runs else "none yet"
        return [f"No run '{run_id}' in data/{name}. Run ids: {ids}."]
    pad = " " * 11
    lines = [f"Run {run['run_id']} · {run['model']} · sut {run['sut']} · {run['date']}", "",
             f"  ticket   {indent(run['ticket'], pad)}",
             f"  triage   label {run['label'] or '?'} · priority {run['priority'] or '?'}"]
    if run["triage_problem"]:
        lines.append(f"  problem  {indent(run['triage_problem'], pad)}")
    lines.append(f"  reply    {indent(run['reply'], pad)}")
    if not run["tools"]:
        lines.append("  tools    none")
    for i, step in enumerate(run["tools"], 1):
        args = ", ".join(f"{k}={value(v)}" for k, v in (step.get("input") or {}).items())
        lines.append(f"  {'tools' if i == 1 else '':<8} {i}. {step['tool']}({args})")
        lines.append(f"{pad}   -> {indent(step['output'], pad + '      ')}")
    lines += [f"  answer   {indent(run['answer'], pad)}", f"  stop     {run['stop']}"]
    return lines



def count_modes(notes: list[dict[str, Any]]) -> list[tuple[str, int, list[str]]]:
    groups: dict[str, list[str]] = {}
    for note in notes:
        groups.setdefault(note["mode"], []).append(note["run_id"])
    return sorted(((mode, len(ids), ids) for mode, ids in groups.items()), key=lambda m: (-m[1], m[0]))


def show_count(notes: list[dict[str, Any]], name: str, tickets: int) -> list[str]:
    if not notes:
        return [f"No notes in data/{name} yet. Read a run (analyse read t01), then write one line per run that went",
                'wrong: {"run_id": "t01", "note": "what you saw, in plain words", "mode": "a short name"}']
    modes = count_modes(notes)
    runs = len({n["run_id"] for n in notes})
    width = max(len("mode"), *(len(m) for m, _, _ in modes))
    lines = [f"Failure modes in data/{name} · {len(notes)} notes on {runs} of {tickets} runs", "",
             f"  {'mode':<{width}}  count  share  e.g."]
    for mode, n, ids in modes:
        lines.append(f"  {mode:<{width}}  {n:>5}  {percent(n, len(notes)):>4}%  {', '.join(ids[:2])}")
    lines += ["", f"  Fix the top one first ({modes[0][0]}), run again, and compare."]
    return lines


def show_compare(before: list[dict[str, Any]], after: list[dict[str, Any]], names: tuple[str, str],
                 tickets: int) -> list[str]:
    b = {m: n for m, n, _ in count_modes(before)}
    a = {m: n for m, n, _ in count_modes(after)}
    modes = sorted(set(b) | set(a), key=lambda m: (-b.get(m, 0), -a.get(m, 0), m))
    width = max(len("runs with a note"), *(len(m) for m in modes)) if modes else len("runs with a note")
    lines = [f"Before and after · data/{names[0]} -> data/{names[1]}", "",
             f"  {'mode':<{width}}  before  after"]
    for mode in modes:
        lines.append(f"  {mode:<{width}}  {b.get(mode, 0):>6}  {a.get(mode, 0):>5}")
    noted_b, noted_a = len({n['run_id'] for n in before}), len({n['run_id'] for n in after})
    lines += [f"  {'runs with a note':<{width}}  {noted_b:>6}  {noted_a:>5}   of {tickets}"]
    return lines


def main(args: list[str]) -> int:
    def opt(name: str, default: str) -> str:
        return args[args.index(name) + 1] if name in args else default

    sub = args[0] if args else "count"
    tickets = len(read_jsonl("tickets.jsonl"))
    if sub == "run":
        if "--local" not in args and "--live" not in args:
            print("analyse run needs a model: add --local (Ollama, free). The recorded run is already in data/runs.jsonl:"
                  "\n  analyse read t01")
            return 1
        run_all(opt("--sut", "v1"), opt("--out", "runs.mine.jsonl"), int(opt("--limit", "0")), "--resume" in args)
        return 0
    if sub == "read":
        name = opt("--runs", "runs.jsonl")
        lines = read_run(read_jsonl(name), args[1] if len(args) > 1 else "t01", name)
        print("\n".join(lines))
        return 1 if lines[0].startswith("No run") else 0
    if sub == "count":
        name = opt("--notes", "notes.jsonl")
        print("\n".join(show_count(read_jsonl(name), name, tickets)))
        return 0
    if sub == "compare":
        before, after = (args[1], args[2]) if len(args) > 2 else ("notes.jsonl", "notes-v1.1.jsonl")
        print("\n".join(show_compare(read_jsonl(before), read_jsonl(after), (before, after), tickets)))
        return 0
    print(f"unknown: analyse {sub}. Use run, read, count or compare.")
    return 1
