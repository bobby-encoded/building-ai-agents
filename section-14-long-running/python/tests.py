import os
import sys
import tempfile
from dataclasses import replace
from pathlib import Path

import building_on  # noqa: F401
from compare import SECRET
from longrun import BACKLOG, Crash, Job, work_day
from planner import run
from saleday import AFTER, CACHE_ROWS, COST_BUDGET, LATENCY_BUDGET, ROWS, compound, report, simulate

os.environ["DESK_SECRET"] = SECRET


def test_fixed_plan_fails_and_replanning_finishes() -> None:
    assert not run(False, {"payments_api"}).finished
    done = run(True, {"payments_api"})
    assert done.finished and done.replans == 1 and "ledger export" in done.results["total the refunds"]


def test_no_alternative_hands_the_job_to_a_person_with_the_work_done() -> None:
    out = run(True, {"payments_api", "save_report"})
    assert not out.finished and len(out.results) == 3 and "handed to a person" in out.lines[-1]


def test_resume_from_files_finishes_the_backlog_once() -> None:
    with tempfile.TemporaryDirectory() as folder:
        Job(Path(folder)).start(BACKLOG)
        first = work_day(Job(Path(folder)), 10, lambda _: None)
        second = work_day(Job(Path(folder)), 100, lambda _: None)
        job = Job(Path(folder))
        assert (first.done, second.done) == (10, 14) and all(done for done, *_ in job.todo())
        assert [n for n in job.notes() if n.startswith("refund requested")] == ["refund requested: 3141 on T02"]


def test_crash_at_stops_after_that_ticket_and_the_rerun_resumes() -> None:
    with tempfile.TemporaryDirectory() as folder:
        Job(Path(folder)).start(BACKLOG)
        try:
            work_day(Job(Path(folder)), 24, lambda _: None, crash_at=4)
            raise AssertionError("--crash-at 4 didn't stop the run")
        except Crash as stop:
            assert str(stop) == "crashed after T04 (--crash-at 4)", stop
        job = Job(Path(folder))
        assert [done for done, *_ in job.todo()][:5] == [True, True, True, True, False]
        lines: list[str] = []
        again = work_day(Job(Path(folder)), 24, lines.append)
        assert again.done == 20 and lines[0].startswith("T05 ") and again.skipped_refunds == 7, lines[0]
        assert [n for n in job.notes() if n.startswith("refund requested")] == ["refund requested: 3141 on T02"]


def test_context_is_compacted_into_notes() -> None:
    with tempfile.TemporaryDirectory() as folder:
        Job(Path(folder)).start(BACKLOG)
        day = work_day(Job(Path(folder)), 24, lambda _: None)
        assert day.compactions >= 2 and any(n.startswith("compacted:") for n in Job(Path(folder)).notes())



def test_sale_day_simulation_is_the_same_every_run() -> None:
    assert report() == report()
    a, b = simulate(AFTER), simulate(AFTER)
    assert [t.done_at for t in a.tickets] == [t.done_at for t in b.tickets] and a.spent == b.spent


def test_each_fix_moves_its_own_number() -> None:
    before, queue, jitter, bucket, fair, route, durable = (simulate(setup) for _, setup in ROWS)
    assert before.errors_429 > 1000 and before.failed() > 100 and before.p95() == -1
    assert before.peak_in_flight > queue.peak_in_flight == 2
    assert jitter.retries * 10 < queue.retries and jitter.failed() < queue.failed()
    assert bucket.errors_429 == 0 and bucket.failed() <= 1
    assert fair.p95("others") * 2 < bucket.p95("others") and fair.p95() > bucket.p95()
    assert before.cost_per_ticket() > COST_BUDGET >= route.cost_per_ticket() and 0 < route.p95() <= LATENCY_BUDGET
    assert route.refund_twice == 1 and durable.refund_twice == 0


def test_a_spend_cap_429_is_never_retried() -> None:
    cap = 300_000_000
    naive, stop = simulate(replace(AFTER, spend_cap=cap)), simulate(replace(AFTER, spend_cap=cap, stop_on_cap=True))
    assert naive.retries_after_cap > 0 and naive.failed() > 100
    assert stop.retries_after_cap == 0 and stop.failed() == 0 and stop.waiting() > 100


def test_cached_reads_raise_throughput_only_where_they_dont_count() -> None:
    none, blind, aware, counted = (simulate(setup) for _, setup in CACHE_ROWS)
    assert aware.busiest_ten > none.busiest_ten == blind.busiest_ten == counted.busiest_ten
    assert aware.p95() < none.p95() and counted.cost_per_ticket() < none.cost_per_ticket()


def test_stepping_up_avoids_the_ramp_limit() -> None:
    burst, stepped = simulate(replace(AFTER, ramp="burst")), simulate(replace(AFTER, ramp="stepped"))
    assert burst.ramp_429 > 0 and stepped.ramp_429 == 0


def test_compound_reliability() -> None:
    lines = compound()
    assert "0.95" in lines[0] and "0.60" in lines[9] and "0.975" in lines[9]


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
