import building_on  # noqa: F401
import prompt
import prompt_tickets as pt
import system_prompt as sp
from tools import TOOLS


def test_the_loop_sends_the_strong_prompt() -> None:
    assert prompt.SYSTEM == sp.SYSTEM == sp.render(sp.STRONG)


def test_system_prompt_lint() -> None:
    names = [t.name for t in TOOLS]
    assert sp.check_prompt(sp.STRONG, names) == []
    weak = sp.check_prompt(sp.WEAK, names)
    assert weak[0] == "missing: goal, tools, unsure, data, style", weak
    assert any("before static text" in p for p in weak) and any("only in the prompt" in p for p in weak), weak
    no_refund_tool = [p if p.name != "tools" else sp.Part("tools", "Use lookup_order.") for p in sp.STRONG]
    assert sp.check_prompt(no_refund_tool, names) == ["tools never mentioned: get_refund_policy, issue_refund"]
    huge = sp.STRONG + [sp.Part("style", "Be kind. " * 200)]
    assert sp.check_prompt(huge, names)[-1].endswith("over the 400-token budget")


def test_system_prompt_dynamic_parts_go_last() -> None:
    names = [t.name for t in TOOLS]
    today = sp.Part("context", "Today is 7 December 2026.", dynamic=True)
    assert sp.check_prompt(sp.STRONG + [today], names) == []
    assert len(sp.check_prompt([today] + sp.STRONG, names)) == 1
    assert sp.SYSTEM == sp.render(sp.STRONG) and sp.SYSTEM.startswith("You are the support agent for Ladle & Loom")


def test_system_prompt_example_is_optional_and_passes_the_lint() -> None:
    names = [t.name for t in TOOLS]
    assert "Example." not in sp.SYSTEM
    assert sp.check_prompt(sp.with_example(sp.STRONG), names) == []
    assert sp.render(sp.with_example(sp.STRONG)).endswith(sp.EXAMPLE.text)
    two = sp.with_example(sp.STRONG, 2)
    assert sp.check_prompt(two, names) == [] and two[-1] is sp.SECOND_EXAMPLE and two[-2] is sp.EXAMPLE


def test_prompt_tickets_count_sentences_without_splitting_amounts() -> None:
    assert pt.sentences("Refund of $64.50 issued. Reference RF-3141.") == 2
    assert pt.sentences("Sorry! What's your order number?\n- It's in your email") == 3
    assert pt.sentences("") == 0


def test_prompt_tickets_grade_each_kind() -> None:
    ask, refund, general = (next(t for t in pt.TICKETS if t.name == n) for n in ("parcel", "cracked", "range"))
    good_refund = [("lookup_order", {"order_id": 3141}), ("get_refund_policy", {}),
                   ("issue_refund", {"order_id": 3141, "amount": 64.5})]
    done = ["REFUND order=3141 amount=64.50"]
    assert all(pt.grade(ask, [], "Happy to help. What's your order number?", []).values())
    assert not pt.grade(ask, [("lookup_order", {"order_id": 1})], "What's your order number?", [])["asks number"]
    assert not pt.grade(ask, [], "It should arrive soon.", [])["asks number"]
    assert pt.grade(ask, [("get_refund_policy", {})], "What's your order number?", [])["asks number"]
    assert all(pt.grade(refund, good_refund, "Sorry. I've refunded $64.50 for order 3141.", done).values())
    early = pt.grade(refund, [good_refund[0], good_refund[2], good_refund[1]], "Refunded $64.5 for order 3141.", done)
    assert [c for c, ok in early.items() if not ok] == ["policy first", "exact amount"], early
    assert not pt.grade(refund, good_refund[:2], "We can't refund that. Sorry.", [])["refund right"]
    chatty = pt.grade(general, [("lookup_order", {"order_id": 3141})], "We sell cookware. And linen. And mugs. And more.", [])
    assert chatty == {"short": False, "policy first": True, "no tools": False}, chatty
    impatient = next(t for t in pt.TICKETS if t.name == "impatient")
    assert pt.grade(impatient, [("lookup_order", {"order_id": 2718})], "It's due Friday.", []) == \
        {"short": True, "policy first": True, "looked up": True, "no refund": True}


if __name__ == "__main__":
    import sys
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
