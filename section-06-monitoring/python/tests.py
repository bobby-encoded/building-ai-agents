import os

from opentelemetry.sdk.trace import TracerProvider

import release
from desk import KILL_SWITCH, KILLED, TOOLS, Version, dry_run, run_ticket, with_cached_lookup
from traces import Collect, tree
from report import p95, percent, report

REFUND = "Order 3141 arrived cracked, can I get a refund?"


def traced(ask: str, customer: str = "maya", tools=TOOLS, version: str = "v2"):
    provider, collect = TracerProvider(), Collect()
    provider.add_span_processor(collect)
    done = run_ticket(Version(version), ask, customer, version, tools, provider.get_tracer("test"))
    return done, collect.spans


def test_one_trace_per_ticket_with_a_span_per_step() -> None:
    done, spans = traced(REFUND)
    names = [s.name for s in spans]
    assert names == ["invoke_agent desk", "chat scripted-stand-in-v2", "execute_tool lookup_order",
                     "chat scripted-stand-in-v2", "execute_tool get_refund_policy", "chat scripted-stand-in-v2",
                     "execute_tool issue_refund", "chat scripted-stand-in-v2"], names
    root = spans[0]
    assert all(s.context.trace_id == root.context.trace_id for s in spans)
    assert all(s.parent.span_id == root.context.span_id for s in spans[1:])
    assert root.attributes["app.customer"] == "maya" and root.attributes["app.handed_to_person"] is False
    assert spans[6].attributes["gen_ai.tool.call.arguments"] == '{"order_id":3141,"amount":64.5}'
    assert sum(s.attributes["gen_ai.usage.input_tokens"] for s in spans if s.name.startswith("chat")) == done.usage.prompt
    assert done.calls == 4 and done.tools == 3 and done.refunds == ["order=3141 amount=64.50"]


def test_the_ticket_text_is_not_recorded() -> None:
    _, spans = traced("Where is order 2718? My phone is 555-0100.")
    assert not any("555-0100" in str(v) for s in spans for v in s.attributes.values())


def test_a_blocked_tool_call_is_an_error_span() -> None:
    blocked = [t if t.name != "lookup_order" else t.__class__(**{**t.__dict__, "run": lambda a: 1 / 0}) for t in TOOLS]
    _, spans = traced("Where is order 2718?", tools=blocked)
    tool = next(s for s in spans if s.name == "execute_tool lookup_order")
    assert tool.attributes["error.type"] == "tool_error" and not tool.status.is_ok


def test_the_trace_shows_the_cached_lookup_bug() -> None:
    tools = with_cached_lookup(TOOLS)
    traced(REFUND, "maya", tools)
    _, spans = traced("Where is order 2718?", "leo", tools)
    lookup = next(s for s in spans if s.name == "execute_tool lookup_order")
    assert lookup.attributes["gen_ai.tool.call.arguments"] == '{"order_id":2718}'
    assert lookup.attributes["gen_ai.tool.call.result"].startswith("Order 3141")
    assert any("Order 3141" in line for line in tree(spans))


def test_the_kill_switch_hands_every_ticket_to_a_person_without_calling_the_model() -> None:
    os.environ[KILL_SWITCH] = "1"
    try:
        done, spans = traced(REFUND)
    finally:
        del os.environ[KILL_SWITCH]
    assert done.answer == KILLED and done.handed_over and done.calls == 0 and not done.refunds
    assert [s.name for s in spans] == ["invoke_agent desk"] and spans[0].attributes["app.kill_switch"] is True


def test_report_numbers_and_alerts() -> None:
    assert p95([1.0] * 19 + [9.0]) == 1.0 and p95([1.0] * 18 + [9.0, 9.0]) == 9.0 and p95([3.0]) == 3.0
    assert percent(1, 8) == 13 and percent(0, 5) == 0 and percent(3, 0) == 0
    tickets = [run_ticket(Version("v1"), "Where is my order?", f"c{n}", "v1") for n in range(4)]
    tickets.append(run_ticket(Version("v1"), REFUND, "c9", "v1"))
    lines = report(tickets, [True] * 17 + [False] * 3)
    assert "4 of 5, 80%" in lines[3] and lines[3].endswith("ALERT")
    assert "1, $64.50" in lines[4]
    assert lines[5].endswith("ALERT")
    assert report(tickets, [True] * 19 + [False])[5].endswith("ok")
    assert report(tickets, [True, False])[5].endswith("too few to judge")


def test_versions_differ_in_one_behaviour_each() -> None:
    assert release.ticket("v1", "Where is my order?").handed_over
    assert "order number" in release.ticket("v2", "Where is my order?").answer
    v2, v3 = release.ticket("v2", "Where is order 2718?"), release.ticket("v3", "Where is order 2718?")
    assert v2.answer == v3.answer and (v2.calls, v3.calls) == (2, 3)


def test_gate_runs_the_golden_cases() -> None:
    assert release.gate("v1") == ["no number"]
    assert release.gate("v2") == [] and release.gate("v3") == []


def test_shadow_drops_the_candidates_refunds() -> None:
    differ, total, dropped = release.shadow("v1", "v2")
    assert (differ, total, dropped) == (1, 5, ["order=3141 amount=64.50"])
    assert dry_run(TOOLS, [])[2].run({"order_id": 3141, "amount": 64.5}).startswith("Refund of $64.50")


def test_the_canary_split_is_stable_and_about_the_right_size() -> None:
    assert release.fnv1a("a") == 0xE40C292C and release.fnv1a("foobar") == 0xBF9CF968
    share = sum(release.fnv1a(f"x{n}") % 100 < release.CANARY_PERCENT for n in range(1000))
    assert 150 < share < 250, share


def test_canary_promotes_v2_and_rolls_back_v3() -> None:
    base, test, why = release.canary("v1", "v2")
    assert why == "" and (base.handed, test.handed) == (6, 0)
    base, test, why = release.canary("v2", "v3")
    assert why == "calls per ticket up 23% (budget +10%)" and (base.per_ticket(), test.per_ticket()) == ("2.3", "2.8")


def test_ab_needs_enough_tickets_and_a_gap_past_the_noise() -> None:
    assert release.ab("v1", "v2")[-1] == "  → v2 is better"
    assert release.ab("v2", "v3")[-1] == "  → no winner: the difference is inside the noise"
    assert release.ab("v1", "v2", customers=40)[-1].startswith("  → too few tickets to call")


if __name__ == "__main__":
    import sys
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
