import sys

from agents import (ASK, Faults, Meter, Shared, ToolNotAllowed, call_tool, generalist, handoff_note, parts, routed,
                    specialist, supervisor)
from compare import TICKETS, grade
from local_agents import jobs, tool_input

TWO_PART = "Order 3141 arrived cracked, refund it; and where is my order 2718?"


def test_two_part_ticket_is_split() -> None:
    assert parts(TWO_PART) == [("refunds", 3141), ("shipping", 2718)]


def test_router_handles_only_one_part() -> None:
    answer = routed(TWO_PART, Meter(), Shared())
    assert "Refund" in answer and "2718" not in answer, answer


def test_supervisor_handles_both_parts() -> None:
    answer = supervisor(TWO_PART, Meter(), Shared())
    assert "Refund of $64.50" in answer and "in transit" in answer, answer


def test_handoff_note_carries_what_the_specialist_needs() -> None:
    note = handoff_note("maya", "refunds", 3141, "it arrived cracked")
    assert note == 'customer=maya; task=refunds; order=3141; their words: "it arrived cracked"'


def test_a_specialist_cannot_call_a_tool_outside_its_set() -> None:
    shared = Shared()
    try:
        call_tool("shipping", "issue_refund", {"order_id": 3141, "amount": 64.50}, shared)
        raise AssertionError("the shipping specialist refunded an order")
    except ToolNotAllowed as error:
        assert str(error) == "shipping has no issue_refund tool" and shared.refunds == [], error
    assert call_tool("shipping", "lookup_order", {"order_id": 2718}, shared).endswith("total $119.00, status: in transit, expected Friday.")
    assert [step["tool"] for step in shared.trajectory] == ["lookup_order"]


def test_retry_after_the_side_effect_does_not_refund_twice() -> None:
    shared = Shared()
    supervisor(TWO_PART, Meter(), shared, faults=Faults(after_effect={"refunds"}))
    assert shared.refunds == ["3141:64.50"], shared.refunds


def test_a_dead_specialist_does_not_block_the_others() -> None:
    shared = Shared()
    answer = supervisor(TWO_PART, Meter(), shared, faults=Faults(broken={"shipping"}))
    assert shared.refunds == ["3141:64.50"] and shared.escalated == ["shipping for order 2718"], answer


def test_flaky_specialist_recovers_on_retry() -> None:
    shared = Shared()
    answer = supervisor(TWO_PART, Meter(), shared, faults=Faults(flaky={"shipping"}))
    assert "in transit" in answer and not shared.escalated, answer


def test_specialists_cost_less_than_one_generalist() -> None:
    one, many = Meter(), Meter()
    generalist(TWO_PART, one, Shared())
    supervisor(TWO_PART, many, Shared())
    assert many.cost < one.cost and many.calls > one.calls, (one, many)


def test_section_5_graders_score_the_designs() -> None:
    def answered(design) -> int:
        total = 0
        for case in TICKETS:
            shared = Shared()
            total += all(c.passed for c in grade(case, design(case["text"], Meter(), shared), shared))
        return total
    assert len(TICKETS) == 9 and [answered(d) for d in (generalist, routed, supervisor)] == [9, 7, 9]


def test_wrong_refund_amount_fails_the_arguments_grader() -> None:
    shared = Shared()
    call_tool("refunds", "lookup_order", {"order_id": 3141}, shared)
    call_tool("refunds", "issue_refund", {"order_id": 3141, "amount": 80.0}, shared)
    checks = {c.name: c for c in grade(TICKETS[8], "Refund of $80.00 requested.", shared)}
    assert not checks["arguments"].passed and "lookup said $64.50" in checks["arguments"].detail, checks
    assert not checks["contains"].passed and checks["refund_outcome"].passed


def test_a_note_without_the_order_makes_the_specialist_ask() -> None:
    shared = Shared()
    assert specialist("refunds", "customer=maya; task=refunds", 1, shared, Faults()) == ASK and not shared.refunds
    full = handoff_note("maya", "refunds", 3141, "it arrived cracked")
    assert specialist("refunds", full, 1, shared, Faults()).startswith("Refund of $64.50")


def test_supervisor_plan_and_tool_arguments_parse() -> None:
    plan = jobs('Here you go:\n```json\n[{"task": "refunds", "order_id": 3141}, {"task": "shipping", "order_id": null}]\n```')
    assert plan == [("refunds", 3141), ("shipping", None)], plan
    assert jobs("I can't split this.") == []
    assert tool_input("issue_refund", '{"order_id": "3141", "amount": 64.5}') == {"order_id": 3141, "amount": 64.5}
    assert handoff_note("maya", "shipping", None, "where is it?") == 'customer=maya; task=shipping; order=not given; their words: "where is it?"'


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
