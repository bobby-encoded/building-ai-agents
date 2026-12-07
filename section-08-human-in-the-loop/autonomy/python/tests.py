from autonomy import autonomy_guard, ticket


def test_suggest_drafts_and_moves_no_money() -> None:
    who, money, reply = ticket("suggest", 0.0)
    assert (who, money) == ("drafted for a person", "no refund") and "person" in reply


def test_approve_always_asks_a_person() -> None:
    assert ticket("approve", 1000.0)[:2] == ("a person said yes", "REFUND order=3141 amount=64.50")


def test_act_acts_alone_only_under_the_limit() -> None:
    assert ticket("act", 100.0)[:2] == ("the agent, on its own", "REFUND order=3141 amount=64.50")
    assert ticket("act", 50.0)[0] == "a person said yes"


def test_a_person_saying_no_stops_the_refund_at_every_level() -> None:
    for level, limit in (("approve", 0.0), ("act", 10.0)):
        assert autonomy_guard(level, limit, lambda t, a: False, [])("issue_refund", {"order_id": 3141, "amount": 64.5}) is False


if __name__ == "__main__":
    import sys
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
