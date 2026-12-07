"""Section 14 · Long-running work.

    uv run run.py plan       # a fixed plan vs a plan that replans when a step fails
    uv run run.py backlog    # 24 tickets, a small context budget, two working days, files as memory
    uv run run.py backlog --local [--crash-at N]   # the same backlog on Gemma (Ollama), in ./backlog-job; run it
                                                   # again after a crash and it resumes from todo.md and notes.md
    uv run run.py saleday    # 400 tickets in an hour, simulated: before, each fix, three provider cases
    uv run run.py saleday --local    # 20 tickets at concurrency 1, 2 and 4 on Gemma (Ollama), timed
Same output as the C# version (dotnet run -- <same argument>).
"""

from __future__ import annotations

import os
import sys
import tempfile
from pathlib import Path

import building_on  # noqa: F401
from compare import SECRET
from longrun import BACKLOG, CONTEXT_BUDGET, Crash, Job, work_day
from planner import run
from saleday import local_run, report

PER_DAY = 12


def plan() -> None:
    print("Plan, run, replan: the weekly damaged-goods report for the supplier\n")
    for title, replanning, down in (("fixed plan, payments API down", False, {"payments_api"}),
                                    ("replanning, payments API down", True, {"payments_api"}),
                                    ("replanning, and the report store is down too", True, {"payments_api", "save_report"})):
        print(f"== {title}")
        for line in run(replanning, down).lines:
            print(f"  {line}")
        print()


def backlog() -> None:
    print(f"{len(BACKLOG)} tickets, a {CONTEXT_BUDGET}-token working context, {PER_DAY} tickets a day\n")
    with tempfile.TemporaryDirectory() as folder:
        job = Job(Path(folder))
        job.start(BACKLOG)
        totals = [0, 0, 0]
        for n in (1, 2):
            left = sum(not done for done, *_ in job.todo())
            print(f"== day {n}: {'a fresh start' if n == 1 else 'a new process reads todo.md and notes.md'}, {left} to do")
            day = work_day(Job(Path(folder)), PER_DAY, lambda line: print(f"  {line}"))
            totals = [totals[0] + day.done, totals[1] + day.compactions, totals[2] + day.skipped_refunds]
            print(f"  end of day: {day.done} done, {sum(not d for d, *_ in job.todo())} left\n")
        print(f"== {totals[0]} tickets over 2 days, {totals[1]} compactions, "
              f"{totals[2]} repeat refund requests caught by notes.md")
        print("  notes.md")
        for line in job.notes():
            print(f"    {line}")


def backlog_kept(local: bool, crash_at: int | None) -> None:
    folder = Path("backlog-job")
    folder.mkdir(exist_ok=True)
    job = Job(folder)
    if not job.todo_file.exists() or all(done for done, *_ in job.todo()):
        job.start(BACKLOG)
        print(f"== a fresh start in {folder}/: {len(BACKLOG)} to do")
    else:
        left = sum(not done for done, *_ in job.todo())
        print(f"== resuming: a new process reads {folder}/todo.md and notes.md, {left} to do")
    handle = None
    if local:
        from harness import harness
        from real_model import MODEL, RealModel, available
        if problem := available():
            print(problem)
            return
        print(f"   each ticket on {MODEL} through section 12's harness (local, real model output; yours will differ)")

        def handle(customer: str, text: str) -> tuple[str, list[int]]:
            out = harness(text, [], RealModel(), customer)
            return " ".join(out.answer.split()), out.pending
    try:
        day = work_day(job, len(BACKLOG), lambda line: print(f"  {line}", flush=True), handle, crash_at)
    except Crash as stop:
        print(f"  {stop}: run the same command again to resume")
        sys.exit(1)
    print(f"== {day.done} tickets this run, {day.compactions} compactions, "
          f"{day.skipped_refunds} repeat refund requests caught by notes.md")
    print(f"  {folder}/notes.md")
    for line in job.notes():
        print(f"    {line}")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    os.environ["DESK_SECRET"] = SECRET
    mode = sys.argv[1] if len(sys.argv) > 1 else ""
    crash_at = int(sys.argv[sys.argv.index("--crash-at") + 1]) if "--crash-at" in sys.argv else None
    if mode == "backlog" and ("--local" in sys.argv or crash_at is not None):
        backlog_kept("--local" in sys.argv, crash_at)
    elif mode == "saleday":
        local_run() if "--local" in sys.argv else print("\n".join(report()))
    else:
        modes = {"plan": plan, "backlog": backlog}
        modes[mode]() if mode in modes else print(__doc__)
