import os
import sys
import tempfile
from pathlib import Path

import lab_kit as kit


def test_sections_load_under_their_own_names() -> None:
    for name in ("s01_local_model", "s03_evaluate", "s05_sut", "s05_evals", "s09_llm"):
        assert name in sys.modules, name
    for plain in ("sut", "graders", "models", "llm", "search"):
        assert plain not in sys.modules, plain


def test_golden_and_tickets_are_section_5s_files() -> None:
    assert kit.golden() == kit.s05_evals.read_jsonl("golden.jsonl") and len(kit.golden()) == 13
    assert kit.tickets() == kit.s05_evals.read_jsonl("tickets.jsonl") and len(kit.tickets()) == 40


def test_rag_golden_is_section_3s_loader() -> None:
    path = kit.ROOT / "section-03-rag" / "golden.json"
    assert kit.rag_golden() == kit.s03_evaluate.load_golden(path)
    assert len(kit.rag_golden("held_out")) == 5 and len(kit.rag_golden("dev")) == 16


def test_offline_model_is_section_5s_stand_in() -> None:
    system, ticket = kit.s05_sut.TRIAGE_PROMPT["v1"], "Order 3141 arrived cracked, I'd like a refund."
    answer = kit.model("offline").ask(system, ticket)
    assert answer.text == kit.s05_sut.offline_triage(ticket, "v1")
    assert answer.input_tokens == kit.s05_sut.estimate_tokens(system + ticket)
    assert answer.output_tokens == kit.s05_sut.estimate_tokens(answer.text) and answer.stop == "end_turn"


def test_local_model_is_section_1s_adapter() -> None:
    assert kit.model("local").name == kit.s01_local.MODEL
    real = kit.s01_local.available
    kit.s01_local.available = lambda: "section 1 answered"
    try:
        assert kit.check("local") == "section 1 answered" and kit.check("offline") == ""
    finally:
        kit.s01_local.available = real


def test_grade_is_section_5s_grade() -> None:
    def shape(checks: list) -> list:
        return [(c.name, c.passed, c.detail) for c in checks]
    for case in kit.golden():
        with kit._plain(kit.S05):
            want = kit.s05_evals.grade(case, "v2", False, 0)
        assert shape(kit.grade(case, "offline", version="v2")) == shape(want), case["id"]


def test_repeat_describe_and_bootstrap_are_section_5s() -> None:
    runs = kit.repeat("offline", 3, "v2")
    with kit._plain(kit.S05):
        want = kit.s05_evals.repeated("v2", False, 3, 0.0)
    assert runs == want
    assert kit.describe(runs) == kit.s05_evals.describe(want)
    assert kit.bootstrap([3, 2, 0, 3], 3) == kit.s05_evals.bootstrap([3, 2, 0, 3], 3)
    assert kit.percent(1, 3) == kit.s05_evals.percent(1, 3) == 33


def test_cost_is_section_9s_price_table() -> None:
    assert kit.cost("claude-haiku-5-5", 1000, 200) == kit.s09_llm.cost_usd("claude-haiku-5-5", kit.s09_llm.Usage(1000, 200))
    assert abs(kit.cost("claude-haiku-5-5", 1000, 200) - 0.0002) < 1e-12
    assert kit.cost("a-model-not-in-the-table", 1_000_000, 0) == 2.00


def test_env_file_never_overrides_the_shell_and_skips_empty_values() -> None:
    names = ("LAB_EMPTY", "LAB_FILE", "LAB_SHELL")
    saved = {n: os.environ.pop(n, None) for n in names}
    os.environ["LAB_SHELL"] = "from the shell"
    try:
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / ".env"
            env.write_text("# a comment\nLAB_EMPTY=\nLAB_FILE=from the file\nLAB_SHELL=from the file\n")
            kit.load_env(env)
        assert "LAB_EMPTY" not in os.environ
        assert os.environ["LAB_FILE"] == "from the file"
        assert os.environ["LAB_SHELL"] == "from the shell"
    finally:
        for name, value in saved.items():
            os.environ.pop(name, None)
            if value is not None:
                os.environ[name] = value


def test_offline_is_the_default_even_with_a_key_set() -> None:
    saved = os.environ.get("ANTHROPIC_API_KEY")
    os.environ["ANTHROPIC_API_KEY"] = "sk-not-a-real-key"
    try:
        assert kit.mode([]) == "offline" and kit.mode(["--repeat", "3"]) == "offline"
        assert kit.mode_line(kit.mode([])) == "mode: offline stand-in"
        assert kit.mode(["--local"]) == "local" and kit.mode(["--live"]) == "live"
        assert kit.mode_line("local").startswith("mode: local model: ")
    finally:
        os.environ.pop("ANTHROPIC_API_KEY")
        if saved is not None:
            os.environ["ANTHROPIC_API_KEY"] = saved


def test_live_says_what_it_needs_without_a_key() -> None:
    saved = os.environ.pop("ANTHROPIC_API_KEY", None)
    try:
        assert "ANTHROPIC_API_KEY" in kit.check("live")
    finally:
        if saved is not None:
            os.environ["ANTHROPIC_API_KEY"] = saved


def test_table_fits_each_column_to_its_widest_cell() -> None:
    lines = kit.table(["case", "tokens", "cost"], [["tri-001", 168, "$0.000038"], ["agt-4", 9, "$0"]])
    assert lines == ["  case     tokens       cost",
                     "  -------  ------  ---------",
                     "  tri-001     168  $0.000038",
                     "  agt-4         9         $0"]
    assert kit.table(["a"], []) == ["  a", "  -"]


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
