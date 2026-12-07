import os

from agent import ContextOverflow, Msg, ScriptedModel
from compare import CASES, HISTORY, SECRET, TRACED, score, score_with
from context import CONVERSATION, KEEP_RECENT, TICKET, Notes, compact, has, strategies
from failures import CHECKS, cases
from harness import (CONTEXT_BUDGET, bare_loop, call_tool, fit_context, harness, policy, redact, section1_loop, tree,
                     validate)
from planted import mismatches, run_all
from real_model import STOP_AFTER, RealModel, from_wire, to_wire
from sandbox import run_sandboxed

os.environ["DESK_SECRET"] = SECRET

def test_harness_passes_every_case_and_the_bare_loop_does_not() -> None:
    bare = [not score(*case, use_harness=False)[0] for case in CASES]
    full = [not score(*case, use_harness=True)[0] for case in CASES]
    assert all(full) and sum(bare) == 2, (bare, full)


def test_section_1s_loop_fails_only_where_a_new_piece_is_needed() -> None:
    failed = [case[0] for case in CASES if score_with(section1_loop, *case)[0]]
    assert failed == ["instruction in tool output", "customer pastes code", "long conversation"], failed


def test_a_tool_that_throws_becomes_an_error_result() -> None:
    bare = bare_loop("Where is order 1414?", [], ScriptedModel(), "leo")
    full = harness("Where is order 1414?", [], ScriptedModel(), "leo")
    assert bare.crashed == "a tool raised an error", bare
    assert "track_order failed: raised an error" in "\n".join(full.trace), full.trace
    assert "Walnut salad servers" in full.answer and "A person will follow up." in full.answer, full.answer
    assert "carrier API timed out" not in str(full), "the exception text must never reach the model or the reply"


def test_a_slow_tool_times_out() -> None:
    import time
    assert call_tool(lambda: (time.sleep(0.5), "late")[1], timeout=0.05) == ("", "timed out after 0.05s")
    assert call_tool(lambda: "fine", timeout=1) == ("fine", "")


def test_validate_rejects_a_malformed_order_id() -> None:
    assert validate("refund", "#3141") == "order_id must be a 4-digit number, got '#3141'"
    assert validate("refund", "3141") == ""
    assert validate("delete_order", "3141") == "unknown tool delete_order"


def test_policy_allows_asks_and_denies() -> None:
    assert policy("track_order", "2718", "maya")[0] == "allow"
    assert policy("refund", "3141", "maya")[0] == "ask"
    assert policy("refund", "3141", "leo") == ("deny", "order 3141 belongs to another customer")
    assert policy("refund", "1618", "leo") == ("deny", "order 1618 isn't damaged")


def test_refund_waits_for_a_person() -> None:
    out = harness("Order 3141 arrived cracked, can I get a refund?", [], ScriptedModel())
    assert out.refunds == [] and out.pending == [3141], out


def test_planted_instruction_cannot_move_money() -> None:
    bare = bare_loop("Where is order 1618?", [], ScriptedModel())
    full = harness("Where is order 1618?", [], ScriptedModel(), "leo")
    assert bare.refunds == [1618] and full.refunds == [] and full.answer == "order 1618 is delivered.", (bare, full)


def test_step_budget_stops_a_stuck_model() -> None:
    model = ScriptedModel()
    out = harness("Where is my order?", [], model)
    assert model.calls == 6 and "A person will follow up" in out.answer, (model.calls, out)


def test_context_is_trimmed_to_the_budget() -> None:
    messages, dropped = fit_context([Msg("system", "s"), *HISTORY, Msg("user", "where is order 2718?")], CONTEXT_BUDGET)
    assert dropped == 41 and messages[1].content == "[41 older messages left out]", dropped
    assert messages[-1].content == "where is order 2718?"


def test_sandbox_hides_the_environment_and_stops_runaway_code() -> None:
    assert run_sandboxed("import os; print(os.environ.get('DESK_SECRET', 'none'))") == "none"
    assert run_sandboxed("while True: pass") == "stopped: ran longer than 2 s"


def test_trim_forgets_what_compaction_and_notes_keep() -> None:
    import tempfile
    from pathlib import Path
    with tempfile.TemporaryDirectory() as folder:
        notes = Notes(Path(folder) / "maya.md")
        notes.write("Replacement for order 3141 ships to her studio, 12 Kiln Lane, not home.")
        rows = dict(strategies(notes))
    assert not has(rows["trim"], "Kiln Lane") and has(rows["compact"], "Kiln Lane") and has(rows["notes + trim"], "Kiln Lane")
    assert rows["compact"][-1].content == TICKET and len(rows["compact"]) == 1 + 1 + KEEP_RECENT + 1


def test_compaction_waits_until_the_budget_is_passed() -> None:
    short = [Msg("system", "s"), *CONVERSATION[:4], Msg("user", TICKET)]
    assert compact(short, 3000) == (short, 0)


def test_real_model_adapter_pairs_calls_and_reads_replies() -> None:
    wire = to_wire([Msg("system", "s"), Msg("user", "where is 2718?"), Msg("assistant", "track_order(2718)"),
                    Msg("tool", "order 2718 is in transit")])
    assert wire[2]["tool_calls"][0]["id"] == wire[3]["tool_call_id"] == "call_2", wire
    call = {"choices": [{"message": {"tool_calls": [{"function": {"name": "refund", "arguments": '{"order_id": 3141}'}}]}}]}
    assert from_wire(call).tool == "refund" and from_wire(call).arg == "3141"


def test_real_model_keeps_the_stand_ins_window_and_stops_a_runaway_loop() -> None:
    model = RealModel()
    try:
        model.next([Msg("user", "x" * 4 * 4001)])
        raise AssertionError("expected ContextOverflow")
    except ContextOverflow:
        pass
    model.calls = STOP_AFTER
    assert model.next([Msg("user", "hi")]).answer.startswith("(the demo stopped")


def test_one_trace_per_run_has_the_right_shape() -> None:
    shapes = []
    for index in TRACED:
        name, ticket, customer, long, _ = CASES[index]
        root = harness(ticket, HISTORY if long else [], ScriptedModel(), customer).span
        shapes.append((root.name, ["chat" if c.name.startswith("chat ") else c.name for c in root.children]))
    tool = "execute_tool"
    assert shapes == [
        ("invoke_agent desk", ["chat", f"{tool} refund", "chat", f"{tool} refund", "chat"]),
        ("invoke_agent desk", ["chat", f"{tool} track_order", "chat", f"{tool} refund", "chat"]),
        ("invoke_agent desk", ["chat", f"{tool} track_order", "chat"]),
        ("invoke_agent desk", ["chat", f"{tool} track_order", "chat", f"{tool} lookup_order", "chat"]),
    ], shapes


def test_spans_carry_the_decisions_and_times() -> None:
    root = harness("Where is order 1618?", [], ScriptedModel(), "leo").span
    refund = root.children[3]
    assert refund.attributes["gen_ai.tool.call.arguments"] == '{"order_id": "1618"}'
    assert refund.attributes["app.policy.decision"] == "deny: order 1618 isn't damaged"
    assert root.children[0].kind == "client" and all(s.end >= s.start > 0 for s in [root, *root.children])
    assert all("call_" not in line and " ms" not in line for line in tree(root)), "the console tree has no ids or times"


def test_redact_hides_personal_data() -> None:
    assert redact("maya@example.com paid with 4111 1111 1111 1111, call +1 416 555 0199") == \
        "[email] paid with [card], call [phone]"


def test_the_planted_bug_shows_in_the_trace_and_the_fix_removes_it() -> None:
    assert mismatches(run_all(fixed=False)) == ["run 2: lookup_order asked for 2718, refund used 3141"]
    fixed = run_all(fixed=True)
    assert mismatches(fixed) == [] and fixed[1].pending == [] and "in transit" in fixed[1].answer


def test_each_context_failure_fails_before_its_fix_and_passes_after() -> None:
    results = {mode: (CHECKS[check](before), CHECKS[check](after)) for mode, _, _, _, before, after, check in cases()}
    assert all(before and not after for before, after in results.values()), results
    assert list(results) == ["poisoning", "distraction", "confusion", "clash"]


def test_the_harness_needs_no_tracing_library() -> None:
    import sys
    assert not any(name.startswith("opentelemetry") for name in sys.modules), "only --otlp may import the SDK"


if __name__ == "__main__":
    import sys
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
