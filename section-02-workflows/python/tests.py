import asyncio

import desk
import patterns
from llm import FAST, OfflineLlm

quiet = lambda *_: None
run = asyncio.run


class Fixed:

    def __init__(self, reply: str) -> None:
        self.reply, self.calls = reply, []

    async def ask(self, system, user, tier="smart"):
        self.calls.append((system, user, tier))
        return self.reply


class Slow(OfflineLlm):

    def __init__(self) -> None:
        super().__init__()
        self.in_flight = self.peak = 0

    async def ask(self, system, user, tier="smart"):
        self.in_flight += 1
        self.peak = max(self.peak, self.in_flight)
        await asyncio.sleep(0.01)
        try:
            return await super().ask(system, user, tier)
        finally:
            self.in_flight -= 1


def test_chain_gate_stops_before_the_second_call() -> None:
    llm = OfflineLlm()
    answer = run(patterns.chain(llm, desk.NO_ORDER, quiet))
    assert len(llm.calls) == 1, llm.calls
    assert "order number" in answer, answer


def test_facts_in_a_code_fence_still_parse() -> None:
    fenced = '```json\n{"order_id": 2718, "issue": "late"}\n```'
    assert patterns.gate_facts(patterns.unfence(fenced)) is None
    assert patterns.gate_facts(patterns.unfence('```json\n{"order_id": null, "issue": "damaged"}\n```')) == \
        "no order number in the message"


def test_reply_gate_rules() -> None:
    assert patterns.gate_reply("Order 3141 is on its way.", 3141) is None
    assert patterns.gate_reply("It's on its way.", 3141) == "doesn't mention the order number"
    assert patterns.gate_reply("Order 3141: we guarantee Friday.", 3141) == "makes a guarantee"
    assert patterns.gate_reply("Order 3141 " + "word " * 80, 3141).startswith("too long")


def test_route_sends_general_questions_to_the_fast_model() -> None:
    llm = OfflineLlm()
    run(patterns.route(llm, desk.TICKETS[2], quiet))
    assert [c.tier for c in llm.calls] == [FAST, FAST], llm.calls


def test_route_falls_back_on_an_unknown_label() -> None:
    llm = Fixed("billing?!")
    run(patterns.route(llm, "hello", quiet))
    assert llm.calls[1][0] == patterns.HANDLERS["general"][0]


def test_sectioning_really_runs_in_parallel() -> None:
    llm = Slow()
    run(patterns.sectioning(llm, desk.CARD_IN_TICKET, quiet))
    assert llm.peak == 2, llm.peak


def test_sectioning_holds_sensitive_messages() -> None:
    final = run(patterns.sectioning(OfflineLlm(), desk.CARD_IN_TICKET, quiet))
    assert final.startswith("Held for a person"), final


def test_vote_majority() -> None:
    assert run(patterns.vote(OfflineLlm(), desk.OUTAGE, quiet)) is True
    assert run(patterns.vote(OfflineLlm(), desk.TICKETS[2], quiet)) is False


def test_plan_is_checked_like_any_input() -> None:
    assert patterns.parse_plan('```json\n["a", "b"]\n```') == ["a", "b"]
    assert patterns.parse_plan('["1","2","3","4","5","6","7"]') == ["1", "2", "3", "4", "5"]
    for bad in ('{"a": 1}', '[1, 2]'):
        try:
            patterns.parse_plan(bad)
        except ValueError:
            continue
        raise AssertionError(f"accepted {bad}")


def test_evaluator_passes_in_three_rounds() -> None:
    llm = OfflineLlm()
    draft, passed = run(patterns.evaluate_optimize(llm, desk.REFUND_COMPLAINT, quiet))
    assert passed and "5-7 business days" in draft, draft
    assert "approves" in draft and "refunded" not in draft, draft
    assert len(llm.calls) == 6, len(llm.calls)


def test_judge_fails_a_reply_that_claims_a_refund() -> None:
    llm = OfflineLlm()
    claimed = "Sorry it arrived broken. We've refunded the full $64.50. It reaches your card in 5-7 business days."
    verdict = run(llm.ask(patterns.JUDGE, claimed, FAST))
    assert verdict.startswith("FAIL") and "already happened" in verdict, verdict
    promised = "Sorry it arrived broken. Once a person approves it, we'll refund $64.50 in 5-7 business days."
    assert run(llm.ask(patterns.JUDGE, promised, FAST)) == "PASS"


def test_evaluator_stops_at_the_cap() -> None:
    llm = Fixed("FAIL: never good enough")
    _, passed = run(patterns.evaluate_optimize(llm, "x", quiet, max_rounds=2))
    assert passed is False and len(llm.calls) == 4, llm.calls


if __name__ == "__main__":
    import sys
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
