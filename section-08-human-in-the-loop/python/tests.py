import os
import sqlite3
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent


def cli(db: str, *args: str) -> str:
    env = {**os.environ, "DURABLE_DB": db, "ANTHROPIC_API_KEY": ""}
    return subprocess.run([sys.executable, str(HERE / "durable.py"), *args], env=env,
                          capture_output=True, text=True).stdout


def effects(db: str) -> list[str]:
    with sqlite3.connect(db) as conn:
        return [row[0] for row in conn.execute("SELECT action FROM ledger ORDER BY created_at")]


def fresh_db() -> str:
    return str(Path(tempfile.mkdtemp()) / "durable.sqlite3")


def finish(db: str) -> str:
    for _ in range(5):
        out = cli(db, "resume", "t1")
        if "COMPLETED" in out:
            return out
    raise AssertionError("never completed")


def test_crash_before_approval_then_resume() -> None:
    for step in range(1, 6):
        db = fresh_db()
        cli(db, "run", "--run-id", "t1", "--crash-at", str(step))
        assert "PARKED" in cli(db, "resume", "t1"), step
        cli(db, "approve", "t1")
        assert effects(db) == ["refund", "email"], (step, effects(db))


def test_crash_after_approval_never_refunds_twice() -> None:
    for step in range(7, 11):
        db = fresh_db()
        cli(db, "run", "--run-id", "t1")
        cli(db, "approve", "t1", "--crash-at", str(step))
        finish(db)
        assert effects(db) == ["refund", "email"], (step, effects(db))


def test_rejected_means_no_refund() -> None:
    db = fresh_db()
    cli(db, "run", "--run-id", "t1")
    out = cli(db, "reject", "t1")
    assert "COMPLETED" in out and effects(db) == ["email"], (out, effects(db))


def test_no_answer_for_three_days_times_out() -> None:
    db = fresh_db()
    cli(db, "run", "--run-id", "t1")
    assert "0 expired" in cli(db, "tick", "--pretend-days", "1")
    out = cli(db, "tick", "--pretend-days", "4")
    assert "COMPLETED" in out and "refund" not in effects(db), (out, effects(db))


def test_transient_errors_are_retried() -> None:
    db = fresh_db()
    out = cli(db, "run", "--run-id", "t1", "--flaky")
    assert "retry  model: 529" in out and "PARKED" in out, out


def test_parked_run_tells_the_customer_what_happens_next() -> None:
    db = fresh_db()
    assert "customer sees: We've checked your order" in cli(db, "run", "--run-id", "t1")


def test_status_shows_the_approval_deadline() -> None:
    db = fresh_db()
    cli(db, "run", "--run-id", "t1")
    out = cli(db, "status")
    assert "t1" in out and "waiting" in out and "deadline in 3.0 days" in out, out


def test_live_without_a_key_stops_before_starting() -> None:
    db = fresh_db()
    assert "--live needs ANTHROPIC_API_KEY" in cli(db, "run", "--run-id", "t1", "--live")
    assert "t1" not in cli(db, "status")


def test_only_end_turn_is_a_final_answer() -> None:
    from refund_agent import stopped_early
    assert stopped_early("end_turn") is None and stopped_early("tool_use") is None
    for stop in ("max_tokens", "refusal"):
        assert stopped_early(stop) is not None and stop in stopped_early(stop), stop


def test_approver_sees_the_whole_decision() -> None:
    db = fresh_db()
    cli(db, "run", "--run-id", "t1")
    out = cli(db, "review", "t1")
    for line in ("Wants to       refund $64.50 to the original payment method for order 3141  (can't be undone)",
                 "Why            Delivered damaged in transit", "Check          amount equals the order total ✓",
                 "No answer      in 3.0 days it times out"):
        assert line in out, (line, out)


def test_card_numbers_never_reach_the_approver() -> None:
    from refund_agent import approval_request
    card = approval_request("t1", "Order 3141 cracked, I paid with 4111 1111 1111 1234", {"order_id": 3141, "amount": 6.45}, 2.5)
    assert card["customer_said"] == "Order 3141 cracked, I paid with [card ending 1234]", card
    assert "✗" in card["check"] and card["on_no_answer"].startswith("in 2.5 days")
    assert card["reason"].startswith("(the agent gave no reason")


def test_a_second_decision_changes_nothing() -> None:
    db = fresh_db()
    cli(db, "run", "--run-id", "t1")
    cli(db, "approve", "t1")
    out = cli(db, "reject", "t1")
    assert "already approved by support-lead: nothing changed" in out and effects(db) == ["refund", "email"], out


def test_an_email_that_fails_for_good_goes_to_a_person() -> None:
    db = fresh_db()
    cli(db, "run", "--run-id", "t1")
    out = cli(db, "approve", "t1", "--email-down")
    assert "COMPLETED" in out and "needs a person" in out, out
    assert effects(db) == ["refund", "handoff"], effects(db)
    card = cli(db, "review", "t1")
    assert "To do          email the customer by hand about RF-3141 ($64.50, order 3141)" in card, card
    cli(db, "resume", "t1")
    assert effects(db) == ["refund", "handoff"], effects(db)


def test_two_tickets_for_one_order_pay_once() -> None:
    db = fresh_db()
    cli(db, "run", "--run-id", "t1")
    cli(db, "approve", "t1")
    cli(db, "run", "--run-id", "t2", "--ticket", SECOND_TICKET)
    out = cli(db, "approve", "t2")
    assert "refused refund: order 3141 already refunded under key t1:toolu_03" in out, out
    assert effects(db) == ["refund", "email", "email"], effects(db)
    with sqlite3.connect(db) as conn:
        assert conn.execute("SELECT order_id, amount FROM refunds").fetchall() == [(3141, 64.5)]
        told = conn.execute("SELECT detail FROM ledger WHERE run_id = 't2' AND action = 'email'").fetchone()[0]
    assert told.startswith("Order 3141 is already refunded: $64.50"), told


SECOND_TICKET = "Order 3141 came cracked. Sending this again in case the first one got lost."


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
