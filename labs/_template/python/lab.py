import sys

import building_on  # noqa: F401
import lab_kit as kit

REPEATS = 3
PRICED_AS = "claude-haiku-5-5"


def experiment(kind: str) -> list:
    cases = kit.golden()
    runs = kit.repeat(kind, REPEATS)
    counts, total = [r["passed"] for r in runs], len(cases)
    low, high = kit.bootstrap([sum(r["cases"][c["id"]] for r in runs) for c in cases], REPEATS)
    model = kit.model(kind)
    answers = [model.ask(kit.s05_sut.TRIAGE_PROMPT["v1"], c["input"]) for c in cases]
    tokens_in, tokens_out = sum(a.input_tokens for a in answers), sum(a.output_tokens for a in answers)
    return [model.name, total, REPEATS, f"{min(counts)}/{total} to {max(counts)}/{total}", f"{low}% to {high}%",
            tokens_in + tokens_out, f"${kit.cost(PRICED_AS, tokens_in, tokens_out):.6f}"]


def main(argv: list[str]) -> int:
    kind = kit.mode(argv)
    print(kit.mode_line(kind))
    problem = kit.check(kind)
    if problem:
        print(f"✗ {problem}")
        return 1
    print("Hello lab · section 5's golden set, graded by section 5's graders\n")
    print("\n".join(kit.table(["model", "cases", "repeats", "passed", "90% interval", "tokens", "est. cost"], [experiment(kind)])))
    print(f"\n  est. cost: what {PRICED_AS} would charge for these tokens (section 9's price table), not a bill.")
    return 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main(sys.argv[1:]))
