import os
import sqlite3
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
TICKET = "Order 3141 arrived cracked. I want my money back."


def cli(state: str, *args: str, crash: bool = False) -> str:
    env = {**os.environ, "LANGGRAPH_STATE": state, "LANGGRAPH_OFFLINE": "1", "CRASH_AFTER_REFUND": "1" if crash else ""}
    done = subprocess.run([sys.executable, str(HERE / "refund_graph.py"), *args], env=env, capture_output=True, text=True)
    return done.stdout + done.stderr


def refunds(state: str) -> int:
    with sqlite3.connect(Path(state) / "ledger.sqlite3") as conn:
        exists = conn.execute("SELECT 1 FROM sqlite_master WHERE name = 'refunds'").fetchone()
        return conn.execute("SELECT COUNT(*) FROM refunds").fetchone()[0] if exists else 0


def test_pauses_for_approval_before_any_refund() -> None:
    state = tempfile.mkdtemp()
    out = cli(state, "start", "--thread", "t1", TICKET)
    assert "[paused] Approve this refund?" in out, out
    assert refunds(state) == 0


def test_resume_in_a_new_process_after_a_crash_refunds_once() -> None:
    state = tempfile.mkdtemp()
    cli(state, "start", "--thread", "t1", TICKET)
    assert "[crash]" in cli(state, "resume", "--thread", "t1", "--approve", crash=True)
    out = cli(state, "retry", "--thread", "t1")
    assert "same idempotency key" in out and refunds(state) == 1, out
    assert_plain_reply(out, "Your refund of $64.50 for order 3141 is on its way")


def test_two_threads_for_one_order_pay_once() -> None:
    state = tempfile.mkdtemp()
    cli(state, "start", "--thread", "t1", TICKET)
    cli(state, "resume", "--thread", "t1", "--approve")
    cli(state, "start", "--thread", "t2", "Order 3141 is broken, refund please")
    out = cli(state, "resume", "--thread", "t2", "--approve")
    assert "Refund refused: order 3141 was already refunded" in out and refunds(state) == 1, out
    assert_plain_reply(out, "Order 3141 is already refunded: $64.50")


def assert_plain_reply(out: str, expected: str) -> None:
    reply = [line for line in out.splitlines() if line.startswith("  [agent] ") and "wants" not in line][-1]
    assert expected in reply, reply
    for raw in ("idempotency", "Refund refused", "Do not retry", "already issued at", "under key"):
        assert raw not in reply, (raw, reply)


def test_rejected_refund_is_not_issued() -> None:
    state = tempfile.mkdtemp()
    cli(state, "start", "--thread", "t1", TICKET)
    out = cli(state, "resume", "--thread", "t1", "--reject")
    assert "A person will follow up" in out and refunds(state) == 0, out


def test_in_transit_order_is_not_refunded() -> None:
    state = tempfile.mkdtemp()
    out = cli(state, "start", "--thread", "t1", "Order 2718 hasn't arrived, refund me")
    assert "isn't eligible" in out and "[paused]" not in out, out


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
