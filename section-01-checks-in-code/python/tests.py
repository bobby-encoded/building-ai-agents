import cost
from approval import approve
from local_model import from_wire, to_wire
from loop import CUT_OFF, PAUSED, REFUSED, execute, run
from models import Reply, ScriptedModel, ToolCall, Turn, ToolResult, Usage
from tool_design import TASKS, can_continue
from tool_design import run as run_tools
from tools import AUDIT_LOG, TOOLS, Tool, validate

BY_NAME = {t.name: t for t in TOOLS}
REFUND = "Order 3141 arrived cracked, refund please"
quiet = lambda _line: None


def fresh() -> None:
    AUDIT_LOG.clear()


def test_refund_happy_path() -> None:
    fresh()
    answer = run(ScriptedModel(), REFUND, TOOLS, lambda *_: True, log=quiet)
    assert AUDIT_LOG == ["REFUND order=3141 amount=64.50"], AUDIT_LOG
    assert "RF-3141" in answer, answer


def test_human_rejects_refund() -> None:
    fresh()
    answer = run(ScriptedModel(), REFUND, TOOLS, lambda *_: False, log=quiet)
    assert AUDIT_LOG == [], AUDIT_LOG
    assert "person" in answer, answer


def test_status_question_takes_no_action() -> None:
    fresh()
    answer = run(ScriptedModel(), "Where is order 2718?", TOOLS, lambda *_: True, log=quiet)
    assert AUDIT_LOG == [] and "In transit" in answer, answer


def test_validation_blocks_bad_input() -> None:
    refund = BY_NAME["issue_refund"]
    assert validate(refund, {"order_id": 3141}) == "missing required field 'amount'"
    assert validate(refund, {"order_id": "3141", "amount": 64.5}) == "field 'order_id' must be integer"
    assert validate(refund, {"order_id": 3141, "amount": 64.5, "note": "x"}) == "unknown field 'note'"
    assert validate(refund, {"order_id": 3141, "amount": 640.0}) == "amount 640.00 does not equal the order total 64.50"
    assert validate(refund, {"order_id": 3141, "amount": 64.5}) is None


def test_approval_fails_closed_without_a_terminal() -> None:
    fresh()
    nobody = lambda name, args: approve(name, args, env={}, interactive=False, say=quiet)
    assert not nobody("issue_refund", {"order_id": 3141, "amount": 64.5})
    answer = run(ScriptedModel(), REFUND, TOOLS, nobody, log=quiet)
    assert AUDIT_LOG == [] and "person" in answer, (AUDIT_LOG, answer)


def test_only_auto_approve_1_or_a_yes_approves() -> None:
    args = {"order_id": 3141, "amount": 64.5}
    assert approve("issue_refund", args, env={"AUTO_APPROVE": "1"}, interactive=False, say=quiet)
    assert not approve("issue_refund", args, env={"AUTO_APPROVE": "yes"}, interactive=False, say=quiet)
    assert approve("issue_refund", args, env={}, interactive=True, ask=lambda _q: "y")
    assert not approve("issue_refund", args, env={}, interactive=True, ask=lambda _q: "")


class AlwaysCallsATool:

    def create(self, system, history, tools):
        return Reply("", [ToolCall(f"t{len(history)}", "get_refund_policy", {})])


def test_turn_limit_stops_a_stuck_model() -> None:
    answer = run(AlwaysCallsATool(), "hi", TOOLS, lambda *_: True, max_turns=3, log=quiet)
    assert answer == "Stopped after 3 turns without a final answer.", answer


class Replays:

    def __init__(self, *replies: Reply) -> None:
        self.replies, self.calls = list(replies), 0

    def create(self, system, history, tools):
        self.calls += 1
        return self.replies.pop(0)


def test_every_stop_reason_is_handled() -> None:
    fresh()
    refund = [ToolCall("t1", "issue_refund", {"order_id": 3141, "amount": 64.5})]
    cut = run(Replays(Reply("Refunding", refund, stop_reason="max_tokens")), REFUND, TOOLS, lambda *_: True, log=quiet)
    assert cut == CUT_OFF and AUDIT_LOG == [], (cut, AUDIT_LOG)
    assert run(Replays(Reply("", [], stop_reason="refusal")), REFUND, TOOLS, lambda *_: True, log=quiet) == REFUSED
    paused = Replays(Reply("", [], stop_reason="pause_turn"), Reply("Done.", [], stop_reason="end_turn"))
    assert run(paused, REFUND, TOOLS, lambda *_: True, log=quiet) == "Done." and paused.calls == 2
    odd = run(Replays(Reply("", [], stop_reason="something_new")), REFUND, TOOLS, lambda *_: True, log=quiet)
    assert odd.startswith("Stopped: unexpected stop reason 'something_new'"), odd


def test_pause_turn_does_not_use_up_a_turn_but_cannot_loop_forever() -> None:
    pause = Reply("", [], stop_reason="pause_turn")
    once = Replays(pause, Reply("Done.", [], stop_reason="end_turn"))
    assert run(once, REFUND, TOOLS, lambda *_: True, max_turns=1, log=quiet) == "Done."
    forever = Replays(*[pause] * 10)
    assert run(forever, REFUND, TOOLS, lambda *_: True, log=quiet) == PAUSED and forever.calls == 4


def test_a_tool_that_throws_becomes_an_error_result() -> None:
    def carrier_down(args):
        raise TimeoutError("carrier API timed out at 10.0.0.7 with key sk-secret")
    slow = Tool("lookup_order", "Look up an order.", BY_NAME["lookup_order"].schema, carrier_down)
    result = execute({"lookup_order": slow}, "lookup_order", "t1", {"order_id": 2718}, lambda *_: True)
    assert result.is_error and "unavailable" in result.output, result
    assert "10.0.0.7" not in result.output and "sk-secret" not in result.output and "Timeout" not in result.output
    calls = Replays(Reply("", [ToolCall("t1", "lookup_order", {"order_id": 2718})]),
                    Reply("Sorry, a person will follow up.", [], stop_reason="end_turn"))
    assert run(calls, "Where is order 2718?", [slow], lambda *_: True, log=quiet) == "Sorry, a person will follow up."


def test_validation_accepts_a_boolean_only_where_one_is_wanted() -> None:
    schema = {"type": "object", "properties": {"order_id": {"type": "integer"}, "gift": {"type": "boolean"}},
              "required": ["order_id"]}
    wrap = Tool("wrap_order", "Gift-wrap an order.", schema, lambda args: "ok")
    assert validate(wrap, {"order_id": 3141, "gift": True}) is None
    assert validate(wrap, {"order_id": True}) == "field 'order_id' must be integer"
    assert validate(wrap, {"order_id": 3141, "gift": "yes"}) == "field 'gift' must be boolean"


def test_stand_in_counts_tokens_and_cost() -> None:
    fresh()
    model = ScriptedModel()
    run(model, REFUND, TOOLS, lambda *_: True, log=quiet)
    assert model.calls == 4 and len(model.per_call) == 4
    assert model.per_call[0].prompt < model.per_call[-1].prompt
    assert 0 < cost.cost_usd(model.usage) < 0.01


def test_caching_needs_the_minimum_then_pays() -> None:
    small = [Usage(200, 10), Usage(300, 10)]
    assert sum(map(cost.cost_usd, cost.with_cache(small))) == sum(map(cost.cost_usd, small))
    big = cost.plus_handbook(small)
    cached = cost.with_cache(big)
    assert cached[0].cache_write == 3200 and cached[1].cache_read == 3200 and cached[1].cache_write == 100
    assert sum(map(cost.cost_usd, cached)) < 0.7 * sum(map(cost.cost_usd, big))


def test_task_shaped_tools_use_fewer_calls_and_tokens_and_recover_from_a_typo() -> None:
    api = [run_tools(t[1]) for t in TASKS]
    task = [run_tools(t[2]) for t in TASKS]
    assert sum(a[0] for a in api) > sum(t[0] for t in task) and sum(a[1] for a in api) > 10 * sum(t[1] for t in task)
    assert not can_continue(api[1][2]) and "Recent orders: 3141" in task[1][2]


def test_local_model_wire_format() -> None:
    call = {"id": "c1", "type": "function", "function": {"name": "lookup_order", "arguments": '{"order_id": 3141}'}}
    said_stop = from_wire({"choices": [{"finish_reason": "stop", "message": {"content": "", "tool_calls": [call]}}],
                           "usage": {"prompt_tokens": 300, "completion_tokens": 20}})
    assert said_stop.stop_reason == "tool_use" and said_stop.tool_calls[0].args == {"order_id": 3141}
    assert said_stop.usage.input_tokens == 300
    cut = from_wire({"choices": [{"finish_reason": "length", "message": {"content": "Let me"}}]})
    assert cut.stop_reason == "max_tokens"
    history = [Turn("user", text="hi"), Turn("assistant", reply=said_stop),
               Turn("user", results=[ToolResult("c1", "not found", is_error=True)])]
    wire = to_wire("system", history)
    assert [m["role"] for m in wire] == ["system", "user", "assistant", "tool"]
    assert wire[2]["tool_calls"][0]["id"] == "c1" and wire[3] == {"role": "tool", "tool_call_id": "c1",
                                                                  "content": "[error] not found"}












if __name__ == "__main__":
    import sys
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
