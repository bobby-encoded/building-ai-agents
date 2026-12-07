import json
import sys
from types import SimpleNamespace

import analysis
import evals
import graders as g
import judge as j
import sut


def test_schema_catches_a_bad_label() -> None:
    assert g.schema({"label": "billing", "priority": "low", "reply": "hi"}).passed is False
    assert g.schema(None).detail == "not a JSON object"
    assert g.schema({"label": "refund", "priority": "low", "reply": "hi"}).passed


def test_contains_reports_missing_and_banned() -> None:
    check = g.contains("We guarantee it", ["5-7 business days"], ["guarantee"])
    assert not check.passed and "missing" in check.detail and "contains" in check.detail


def test_tool_order_allows_calls_in_between() -> None:
    steps = [{"tool": t} for t in ("lookup_order", "lookup_order", "get_refund_policy", "issue_refund")]
    assert g.tool_order(steps, ["lookup_order", "get_refund_policy", "issue_refund"]).passed
    assert not g.tool_order(list(reversed(steps)), ["lookup_order", "issue_refund"]).passed


def test_arguments_catch_a_right_order_with_wrong_values() -> None:
    runs = dict(evals.sample_runs())
    order = ["lookup_order", "get_refund_policy", "issue_refund"]
    assert all(g.tool_order(steps, order).passed for steps in runs.values())
    assert g.arguments(runs["right"]).passed
    assert g.arguments(runs["typo"]).detail == "refund $6.45 for order 3141, lookup said $64.50"
    assert g.arguments(runs["other order"]).detail == "refund for order 2718 before looking it up"


def test_v1_passes_everything() -> None:
    summary = evals.run("v1", live=False, quiet=True)
    assert summary["passed"] == summary["total"] == 13, summary


def test_gate_blocks_v2_for_the_three_breaks() -> None:
    baseline = evals.run("v1", live=False, quiet=True)
    reasons = evals.gate(evals.run("v2", live=False, quiet=True), baseline)
    assert "critical case failed: tri-005" in reasons
    assert "critical case failed: agt-002" in reasons
    assert "regressed: tri-001 passed in the baseline" in reasons


def test_gate_refuses_a_different_golden_set() -> None:
    baseline = evals.run("v1", live=False, quiet=True) | {"golden_sha": "something-else"}
    assert evals.gate(evals.run("v1", live=False, quiet=True), baseline)[0].startswith("golden set changed")


def test_course_root_needs_no_env_example() -> None:
    assert evals.DATA.is_dir() and evals.DATA.parent.name == "section-05-evals"


def test_local_mode_explains_a_missing_server() -> None:
    saved, sut.LOCAL_BASE_URL = sut.LOCAL_BASE_URL, "http://127.0.0.1:9/v1"
    try:
        assert sut.local_available().startswith("No model server at http://127.0.0.1:9/v1"), sut.local_available()
    finally:
        sut.LOCAL_BASE_URL = saved


def test_kappa() -> None:
    assert j.cohen_kappa([True, False, True, False], [True, False, True, False]) == 1.0
    assert abs(j.cohen_kappa([True, True, False, False], [True, False, True, False])) < 1e-9


def test_judge_fails_guarantees_and_gushing() -> None:
    assert not j.stand_in("Order 3141 broke", "Sorry! We guarantee a refund by tomorrow for 3141.").passed
    assert not j.stand_in("Order 3141 broke", "So sorry " + "we truly value you " * 8 + "3141 5-7 business days").passed


def test_pass_k_is_repeatable() -> None:
    assert evals.pass_k(5, 0.25) == evals.pass_k(5, 0.25)
    assert evals.fnv1a("tri-001:0") == 721265389


def test_promoted_trace_fails_until_fixed() -> None:
    trace = evals.read_jsonl("traces.jsonl")[0]
    case = evals.promote(trace, "refund", "normal", "tri-010")
    assert case["expected"]["must_include"] == ["3141"] and case["source"] == "live-trace tr-0412"
    assert not all(c.passed for c in evals.grade(case, "v1", live=False))


class Block(SimpleNamespace):
    def model_dump(self, exclude_none: bool = True) -> dict:
        return dict(vars(self))


def test_every_stop_reason_is_handled() -> None:
    try:
        sut.reply_text(SimpleNamespace(stop_reason="max_tokens", content=[Block(type="text", text='{"label": "ref')]))
        raise AssertionError("a cut-off reply was used")
    except sut.CutOff as e:
        assert "max_tokens" in str(e), e
    refund = Block(type="tool_use", id="t1", name="issue_refund", input={"order_id": 3141, "amount": 64.5})
    replies = iter([SimpleNamespace(stop_reason="max_tokens", content=[refund])])
    out = sut.live_agent("system", "ticket", create=lambda **_: next(replies))
    assert out.final == sut.CUT_OFF and out.trajectory == [], out
    replies = iter([SimpleNamespace(stop_reason="pause_turn", content=[]),
                    SimpleNamespace(stop_reason="end_turn", content=[Block(type="text", text="Done.")])])
    assert sut.live_agent("system", "ticket", create=lambda **_: next(replies)).final == "Done."
    assert sut.stop_outcome("refusal") == sut.REFUSED and sut.stop_outcome("tool_use") is None


def test_on_purpose_cases_pass_v1_and_catch_v2() -> None:
    cases = {c["id"]: c for c in evals.read_jsonl("golden.jsonl")}
    for cid in ("tri-007", "tri-008", "tri-009"):
        assert cases[cid]["source"].startswith("on-purpose")
        assert all(c.passed for c in evals.grade(cases[cid], "v1", live=False)), cid
    v2 = {c.name: c for c in evals.grade(cases["tri-008"], "v2", live=False)}
    assert not v2["contains"].passed


def test_bootstrap_matches_csharp() -> None:
    rng = evals.Lcg(5)
    assert [rng.below(13) for _ in range(3)] == [4, 4, 9]
    assert evals.bootstrap([5, 4, 3, 5, 5, 0, 5], 5) == (57, 97)


def test_gate_over_repeats() -> None:
    baseline = evals.run("v1", live=False, quiet=True)
    assert evals.gate_repeated(evals.repeated("v1", False, 5, 0.1), baseline) == []
    reasons = evals.gate_repeated(evals.repeated("v2", False, 3, 0.0), baseline)
    assert "critical case failed in 3 of 3 repeats: tri-005" in reasons
    assert "regressed: tri-001 failed every repeat, passed in the baseline" in reasons


def test_aa_check_shows_the_noise() -> None:
    a, b = evals.aa_check("v1", False, 5, 0.1)
    assert evals.describe(a) == "range 11/13 to 13/13, mean 94%, 90% interval 88% to 98%"
    assert evals.describe(b) == "range 12/13 to 13/13, mean 98%, 90% interval 95% to 100%"


def test_analysis_committed_files() -> None:
    tickets, runs, notes = (analysis.read_jsonl(n) for n in ("tickets.jsonl", "runs.jsonl", "notes.jsonl"))
    assert len(tickets) == len(runs) == 40, (len(tickets), len(runs))
    assert {(r["model"], r["sut"], r["date"]) for r in runs} == {("gemma4:e4b-it-q4_K_M", "v1", "2026-12-06")}
    assert {n["run_id"] for n in notes} <= {r["run_id"] for r in runs}
    modes = analysis.count_modes(notes)
    assert (len(notes), modes[0][:2]) == (33, ("a next step nobody can take", 9)), modes[0]
    after = analysis.read_jsonl("notes-v1.1.jsonl")
    lines = analysis.show_compare(notes, after, ("notes.jsonl", "notes-v1.1.jsonl"), 40)
    assert lines[3].split()[-2:] == ["9", "0"] and lines[-1].split()[-4:] == ["33", "29", "of", "40"], lines


def test_analysis_counts_modes_biggest_first() -> None:
    notes = [{"run_id": r, "note": "", "mode": m} for r, m in
             [("t01", "b mode"), ("t02", "a mode"), ("t03", "c mode"), ("t04", "c mode"), ("t05", "a mode")]]
    assert analysis.count_modes(notes) == [("a mode", 2, ["t02", "t05"]), ("c mode", 2, ["t03", "t04"]),
                                          ("b mode", 1, ["t01"])]
    lines = analysis.show_count(notes, "x.jsonl", 40)
    assert lines[0] == "Failure modes in data/x.jsonl · 5 notes on 5 of 40 runs", lines[0]
    assert lines[3] == "  a mode      2    40%  t02, t05", lines[3]


def test_analysis_empty_notes() -> None:
    assert analysis.show_count([], "notes.mine.jsonl", 40)[0].startswith("No notes in data/notes.mine.jsonl yet")
    assert analysis.read_jsonl("no-such-file.jsonl") == []


def test_analysis_unknown_run_id() -> None:
    runs = [{"run_id": "t01"}, {"run_id": "t40"}]
    assert analysis.read_run(runs, "t99") == ["No run 't99' in data/runs.jsonl. Run ids: t01 to t40."]
    assert analysis.read_run([], "t01", "runs.mine.jsonl") == ["No run 't01' in data/runs.mine.jsonl. Run ids: none yet."]


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
