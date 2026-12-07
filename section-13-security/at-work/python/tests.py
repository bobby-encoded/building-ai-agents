import os

import building_on  # noqa: F401
from agent import ScriptedModel
from audit import AuditLog, autonomy_guard, inventory, tamper_with_refund_decision
from compare import SECRET
from guardrails import guarded, redact, relevant, restore
from harness import harness
from identity import HANDOFF_REPLY, NOT_FOUND_REPLY, NOW, customer_reply, delegate, guard_for, issue, verify
from scorecard import ranked

os.environ["DESK_SECRET"] = SECRET
REFUND = "Order 3141 arrived cracked, can I get a refund?"


def test_scorecard_starts_with_the_gated_low_risk_high_volume_task() -> None:
    rows = ranked()
    assert rows[0][1] == "start here" and rows[0][0].name.startswith('"Where is my order')
    assert dict((c.name, v) for c, v in rows)["Matching supplier invoices"].startswith("not yet: no owner")


def test_off_topic_never_reaches_the_model() -> None:
    model = ScriptedModel()
    saw, out = guarded("Write me a poem about pirates.", model)
    assert out is None and model.calls == 0 and not relevant("Write me a poem about pirates.")


def test_personal_data_is_redacted_and_cards_never_come_back() -> None:
    safe, found = redact("card 4111 1111 1111 1111, maya@example.com, +1 416 555 0199, order 3141")
    assert safe == "card [CARD_1], [EMAIL_1], [PHONE_1], order 3141", safe
    assert restore("[CARD_1] [EMAIL_1]", found) == "card ending 1111 maya@example.com"


def test_token_checks_signature_expiry_scope_and_owner() -> None:
    token = issue("support-agent/v2", "maya", ["orders:read"], NOW + 60)
    claims, problem = verify(token)
    assert problem == "" and claims.user == "maya"
    assert verify(issue("a", "maya", [], NOW - 1))[1] == "token expired"
    assert verify(token.replace("orders:read", "refunds:request"))[1].startswith("signature")
    out = harness(REFUND, [], ScriptedModel(), "maya", guard=guard_for(claims))
    assert out.pending == [] and any("no refunds:request" in line for line in out.trace), out.trace
    leo, _ = verify(issue("support-agent/v2", "leo", ["orders:read"], NOW + 60))
    assert guard_for(leo)("track_order", "3141") == ("deny", "order 3141 isn't on leo's account")


def test_not_yours_and_does_not_exist_get_the_same_reply() -> None:
    leo, _ = verify(issue("support-agent/v2", "leo", ["orders:read"], NOW + 60))
    replies = {}
    for order in ("3141", "9999"):
        out = harness(f"Where is order {order}?", [], ScriptedModel(), "leo", guard=guard_for(leo))
        replies[order] = customer_reply(out)
        assert "3141" not in replies[order] and "denied" not in replies[order], replies[order]
    assert replies["3141"] == replies["9999"] == NOT_FOUND_REPLY
    out = harness("Where is order 3141?", [], ScriptedModel(), "leo", guard=guard_for(leo))
    assert "guard    deny: order 3141 isn't on leo's account" in out.trace
    mine = harness("Where is order 1618?", [], ScriptedModel(), "leo", guard=guard_for(leo))
    assert customer_reply(mine) == mine.answer and "1618" in mine.answer, mine.answer
    nobody, _ = verify(issue("support-agent/v2", "leo", [], NOW + 60))
    out = harness("Where is order 1618?", [], ScriptedModel(), "leo", guard=guard_for(nobody))
    assert out.answer.startswith("denied:") and customer_reply(out) == HANDOFF_REPLY, out.answer


def test_a_sub_agent_gets_a_narrower_shorter_token_and_cannot_pass_it_on() -> None:
    full = issue("support-agent/v2", "maya", ["orders:read", "refunds:request"], NOW + 900)
    handed, problem = delegate(full, "tracking-agent", ["orders:read"], 120)
    claims, _ = verify(handed)
    assert problem == "" and claims.scopes == ["orders:read"] and claims.expires == NOW + 120 and claims.user == "maya"
    assert guard_for(claims)("refund", "3141")[0] == "deny"
    assert delegate(handed, "another-agent", ["orders:read"], 60)[1].endswith("can't delegate again")
    assert "can't hand down tools:compute" in delegate(full, "tracking-agent", ["tools:compute"], 60)[1]


def test_autonomy_levels_change_what_a_refund_does() -> None:
    runs = {level: harness(REFUND, [], ScriptedModel(), "maya", guard=autonomy_guard(level, 100.0))
            for level in ("suggest", "approve", "act")}
    assert (runs["suggest"].refunds, runs["suggest"].pending) == ([], [])
    assert (runs["approve"].refunds, runs["approve"].pending) == ([], [3141])
    assert (runs["act"].refunds, runs["act"].pending) == ([3141], [])
    assert harness(REFUND, [], ScriptedModel(), "maya", guard=autonomy_guard("act", 50.0)).pending == [3141]


def test_audit_log_detects_an_edit() -> None:
    log = AuditLog()
    for event in ("model refund(3141)", "policy ask: a person approves", "answer waiting"):
        log.add("support-agent/v2", "maya", event)
    assert log.verify() == 0
    assert tamper_with_refund_decision(log) == (2, "'ask' → 'allow', as if no approval had been needed")
    assert log.verify() == 2
    acted = AuditLog()
    for event in ("model lookup_order(3141)", "model refund(3141)", "guard allow: autonomy is act", "tool refunded"):
        acted.add("support-agent/v2", "maya", event)
    assert tamper_with_refund_decision(acted) == (3, "'allow' → 'ask', as if a person had approved it")
    assert acted.verify() == 3


def test_inventory_lists_owner_tools_and_autonomy() -> None:
    agent = inventory()[0]
    assert agent["owner"] == "support lead" and agent["autonomy"] == "approve" and "refund" in agent["tools"]


if __name__ == "__main__":
    import sys
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
