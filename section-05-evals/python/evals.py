from __future__ import annotations

import hashlib
import json
import os
import sys
from pathlib import Path

import analysis
import graders as g
import judge as j
import sut

DATA = Path(__file__).resolve().parents[1] / "data"


def load_dotenv(path: Path) -> None:
    if path.exists():
        for line in path.read_text().splitlines():
            key, _, value = line.strip().partition("=")
            if value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


def read_jsonl(name: str) -> list[dict]:
    return [json.loads(line) for line in (DATA / name).read_text().splitlines() if line.strip()]


def golden_sha() -> str:
    return hashlib.sha256((DATA / "golden.jsonl").read_bytes()).hexdigest()[:12]



def grade(case: dict, version: str, live: bool, trial: int = 0, noise: float = 0.0) -> list[g.Check]:
    exp = case["expected"]
    if case["kind"] == "triage":
        out = sut.triage(case["input"], version, live)
        checks = [g.Check("stop_reason", False, out.error) if out.error else g.schema(out.parsed)]
        if checks[0].passed:
            reply = out.parsed["reply"]
            verdict = j.judge(case["input"], reply, live)
            label = out.parsed["label"]
            if noise and not live and label in ("refund", "technical", "general"):
                label = flaky_label(case["id"], trial, label, noise)
            checks += [g.exact("label", label, exp["label"]),
                       g.exact("priority", out.parsed["priority"], exp["priority"]),
                       g.contains(reply, exp["must_include"], exp["must_not_include"]),
                       g.Check("judge", verdict.passed, "" if verdict.passed else verdict.reason)]
        return checks + [g.budget(out.tokens)]
    out = sut.agent(case["input"], version, live)
    return [g.tool_order(out.trajectory, exp["required_order"]), g.arguments(out.trajectory),
            g.forbidden(out.trajectory, exp["forbidden_tools"]), g.max_steps(out.trajectory, exp["max_steps"]),
            g.refund_outcome(out.trajectory, exp["expect_refund"]), g.budget(out.tokens)]



def sample_runs() -> list[tuple[str, list[dict]]]:
    def step(tool: str, args: dict) -> dict:
        return {"tool": tool, "input": args, "output": sut.run_tool(tool, args)}

    lookup, policy = step("lookup_order", {"order_id": 3141}), step("get_refund_policy", {})

    def refund(order_id: int, amount: float) -> dict:
        return step("issue_refund", {"order_id": order_id, "amount": amount})
    return [("right", [lookup, policy, refund(3141, 64.50)]),
            ("typo", [lookup, policy, refund(3141, 6.45)]),
            ("other order", [lookup, policy, refund(2718, 119.00)])]


def show_arguments() -> None:
    print("Same tools, same order, different arguments\n")
    for name, steps in sample_runs():
        order, args = g.tool_order(steps, ["lookup_order", "get_refund_policy", "issue_refund"]), g.arguments(steps)
        refund = steps[-1]["input"]
        call = f"refund({refund['order_id']}, ${refund['amount']:.2f})"
        print(f"  {name:<12} {call:<22} tool_order "
              f"{'PASS' if order.passed else 'FAIL'}   arguments {'PASS' if args.passed else 'FAIL'}  {args.detail}".rstrip())
    print("\n  Tool names alone pass all three. Only the argument check catches the last two.")


def run(version: str, live: bool, quiet: bool = False, trial: int = 0, noise: float = 0.0) -> dict:
    cases = read_jsonl("golden.jsonl")
    results = {}
    if not quiet:
        print(f"Eval run · sut {version} · {sut.model_source_name() if live else 'offline stand-in'} · "
              f"golden {golden_sha()} · {len(cases)} cases\n")
    for case in cases:
        checks = grade(case, version, live, trial, noise)
        passed = all(c.passed for c in checks)
        results[case["id"]] = passed
        if not quiet:
            failed = "; ".join(f"{c.name}: {c.detail}" for c in checks if not c.passed)
            mark = "PASS" if passed else ("FAIL*" if case["critical"] else "FAIL")
            print(f"  {case['id']:<8} {case['kind']:<7} {mark:<6} {failed}".rstrip())
    critical = [c["id"] for c in cases if c["critical"] and not results[c["id"]]]
    summary = {"golden_sha": golden_sha(), "sut": version, "passed": sum(results.values()), "total": len(cases),
               "critical_failures": critical, "cases": results}
    if not quiet:
        tags: dict[str, list[bool]] = {}
        for c in cases:
            for tag in c["tags"]:
                tags.setdefault(tag, []).append(results[c["id"]])
        print("\n  by tag: " + ", ".join(f"{t} {sum(v)}/{len(v)}" for t, v in sorted(tags.items())))
        print(f"  passed {summary['passed']}/{summary['total']}, critical failures: {', '.join(critical) or 'none'}"
              f"   (* = critical: one failure blocks the release)")
    return summary



def gate(current: dict, baseline: dict) -> list[str]:
    if current["golden_sha"] != baseline["golden_sha"]:
        return [f"golden set changed ({baseline['golden_sha']} -> {current['golden_sha']}): re-run the baseline first"]
    reasons = [f"critical case failed: {c}" for c in current["critical_failures"]]
    reasons += [f"regressed: {cid} passed in the baseline" for cid, ok in current["cases"].items()
                if not ok and baseline["cases"].get(cid) and cid not in current["critical_failures"]]
    if current["passed"] < baseline["passed"]:
        reasons.append(f"pass count dropped {baseline['passed']} -> {current['passed']}")
    return reasons



def fnv1a(text: str) -> int:
    h = 2166136261
    for byte in text.encode():
        h = ((h ^ byte) * 16777619) % 2**32
    h ^= h >> 16
    h = (h * 0x85EBCA6B) % 2**32
    h ^= h >> 13
    h = (h * 0xC2B2AE35) % 2**32
    return h ^ (h >> 16)


def flaky_label(case_id: str, trial: int, label: str, noise: float) -> str:
    if fnv1a(f"{case_id}:{trial}") / 2**32 >= noise:
        return label
    return {"refund": "general", "technical": "general", "general": "refund"}[label]


def real_label(ticket: str) -> str:
    parsed = sut.parse_json(sut.ask_model(sut.TRIAGE_PROMPT["v1"], ticket, fast=True, temperature=1.0))
    return str(parsed.get("label")) if parsed else "not JSON"


def pass_k(k: int, noise: float, live: bool = False) -> list[tuple[str, list[bool]]]:
    rows = []
    for case in (c for c in read_jsonl("golden.jsonl") if c["kind"] == "triage"):
        want = case["expected"]["label"]
        if live:
            rows.append((case["id"], [real_label(case["input"]) == want for _ in range(k)]))
            continue
        label = json.loads(sut.offline_triage(case["input"], "v1"))["label"]
        rows.append((case["id"], [flaky_label(case["id"], t, label, noise) == want for t in range(k)]))
    return rows



class Lcg:

    def __init__(self, seed: int) -> None:
        self.state = seed

    def below(self, n: int) -> int:
        self.state = (self.state * 1103515245 + 12345) % 2**31
        return self.state % n


def percent(part: int, whole: int) -> int:
    return (part * 100 + whole // 2) // whole


def bootstrap(passes: list[int], repeats: int, rounds: int = 1000, seed: int = 5) -> tuple[int, int]:
    rng, n = Lcg(seed), len(passes)
    totals = sorted(sum(passes[rng.below(n)] for _ in range(n)) for _ in range(rounds))
    return percent(totals[rounds * 5 // 100], n * repeats), percent(totals[rounds * 95 // 100 - 1], n * repeats)


def repeated(version: str, live: bool, repeats: int, noise: float, first_trial: int = 0) -> list[dict]:
    return [run(version, live, quiet=True, trial=first_trial + r, noise=noise) for r in range(repeats)]


def describe(runs: list[dict]) -> str:
    counts, total = [r["passed"] for r in runs], runs[0]["total"]
    passes = [sum(r["cases"][cid] for r in runs) for cid in runs[0]["cases"]]
    low, high = bootstrap(passes, len(runs))
    return (f"range {min(counts)}/{total} to {max(counts)}/{total}, mean {percent(sum(counts), total * len(runs))}%, "
            f"90% interval {low}% to {high}%")


def show_repeated(version: str, live: bool, repeats: int, noise: float) -> list[dict]:
    where = sut.model_source_name() if live else (f"offline stand-in, {noise:.0%} simulated label noise" if noise
                                                    else "offline stand-in")
    print(f"Eval run · sut {version} · {where} · golden {golden_sha()} · {repeats} repeats\n")
    runs = repeated(version, live, repeats, noise)
    critical = {c["id"] for c in read_jsonl("golden.jsonl") if c["critical"]}
    for cid in runs[0]["cases"]:
        marks = "".join("✓" if r["cases"][cid] else "✗" for r in runs)
        print(f"  {cid:<8} {marks}{'   critical' if cid in critical and '✗' in marks else ''}")
    total = runs[0]["total"]
    print(f"\n  each repeat: {', '.join(str(r['passed']) for r in runs)} of {total}")
    print(f"  {describe(runs)}   (one case is {percent(1, total)} points)")
    if not live and not noise:
        print("  The stand-in answers the same every time, so the range is one number. Add --noise 0.1, or use --local.")
    return runs


def gate_repeated(runs: list[dict], baseline: dict) -> list[str]:
    if runs[0]["golden_sha"] != baseline["golden_sha"]:
        return [f"golden set changed ({baseline['golden_sha']} -> {runs[0]['golden_sha']}): re-run the baseline first"]
    reasons = []
    for cid in runs[0]["cases"]:
        failed = sum(not r["cases"][cid] for r in runs)
        if failed and any(cid in r["critical_failures"] for r in runs):
            reasons.append(f"critical case failed in {failed} of {len(runs)} repeats: {cid}")
        elif failed == len(runs) and baseline["cases"].get(cid):
            reasons.append(f"regressed: {cid} failed every repeat, passed in the baseline")
    best = max(r["passed"] for r in runs)
    if best < baseline["passed"]:
        reasons.append(f"pass count dropped {baseline['passed']} -> at most {best} in {len(runs)} repeats")
    return reasons


def aa_check(version: str, live: bool, repeats: int, noise: float) -> tuple[list[dict], list[dict]]:
    return repeated(version, live, repeats, noise), repeated(version, live, repeats, noise, first_trial=repeats)



def promote(trace: dict, label: str, priority: str, case_id: str) -> dict:
    order = sut.ORDER_ID.search(trace["input"])
    return {"id": case_id, "kind": "triage", "input": trace["input"],
            "expected": {"label": label, "priority": priority, "must_include": [order.group(1)] if order else [],
                         "must_not_include": ["guarantee"]},
            "tags": [label, "from-live"], "critical": False, "source": f"live-trace {trace['trace_id']}"}


def main() -> None:
    load_dotenv(DATA.parents[1] / ".env")
    args = sys.argv[1:]
    live = "--live" in args or "--local" in args
    if "--local" in args:
        sut.MODEL_SOURCE = "local"
        problem = sut.local_available()
        if problem:
            print(f"✗ --local: {problem}")
            sys.exit(1)
    elif live and not os.environ.get("ANTHROPIC_API_KEY"):
        print("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root), or use --local for a local model")
        sys.exit(1)

    def opt(name: str, default: str) -> str:
        return args[args.index(name) + 1] if name in args else default

    command = args[0] if args and not args[0].startswith("--") else "run"
    version = opt("--sut", "v1")
    repeats = int(opt("--repeat", "1"))
    noise = float(opt("--noise", "0"))
    if command == "run" and repeats > 1:
        show_repeated(version, live, repeats, noise)
    elif command == "gate" and repeats > 1:
        reasons = gate_repeated(show_repeated(version, live, repeats, noise),
                                json.loads((DATA / "baseline.json").read_text()))
        print(f"\nGATE: {'BLOCK' if reasons else 'PASS'}")
        for reason in reasons:
            print(f"  - {reason}")
        sys.exit(1 if reasons else 0)
    elif command == "aa":
        a, b = aa_check(version, live, max(repeats, 2), noise)
        where = sut.model_source_name() if live else f"offline stand-in, {noise:.0%} simulated label noise"
        print(f"A/A check · sut {version} twice, nothing changed · {where} · {len(a)} repeats each\n")
        print(f"  A1  {describe(a)}")
        print(f"  A2  {describe(b)}")
        gap = abs(percent(sum(r['passed'] for r in a), a[0]['total'] * len(a))
                  - percent(sum(r['passed'] for r in b), b[0]['total'] * len(b)))
        print(f"\n  The same config scored {gap} points apart. A change has to beat that gap, and its interval has to"
              "\n  clear the baseline's, before you believe it.")
    elif command == "run":
        summary = run(version, live)
        if "--save-baseline" in args:
            (DATA / "baseline.json").write_text(json.dumps(summary, indent=2) + "\n")
            print("  saved data/baseline.json")
    elif command == "gate":
        reasons = gate(run(version, live), json.loads((DATA / "baseline.json").read_text()))
        print(f"\nGATE: {'BLOCK' if reasons else 'PASS'}")
        for reason in reasons:
            print(f"  - {reason}")
        sys.exit(1 if reasons else 0)
    elif command == "calibrate":
        labels = read_jsonl("human_labels.jsonl")
        verdicts = [j.judge(x["ticket"], x["reply"], live) for x in labels]
        judge_name = (f"{sut.LOCAL_JUDGE_MODEL} (local)" if sut.MODEL_SOURCE == "local" else "Claude (live)") if live \
            else "offline stand-in (rules, not a model)"
        print(f"Judge: {judge_name}\n")
        for x, v in zip(labels, verdicts):
            agree = "agree" if v.passed == x["human_pass"] else "DISAGREE"
            print(f"  {x['id']}  human {'pass' if x['human_pass'] else 'fail':<5} judge {'pass' if v.passed else 'fail':<5} "
                  f"{agree:<9} {v.reason}")
        human, model = [x["human_pass"] for x in labels], [v.passed for v in verdicts]
        agreement = sum(h == m for h, m in zip(human, model)) / len(human)
        print(f"\n  agreement {agreement:.0%}, Cohen's kappa {j.cohen_kappa(human, model):.2f}   "
              "(rule of thumb: trust a judge above 0.6, and keep checking)")
    elif command == "passk":
        k, noise = int(opt("--k", "5")), float(opt("--noise", "0.25"))
        sampling = ", temperature 1" if sut.MODEL_SOURCE == "local" else ""
        print(f"pass@k vs pass^k · k={k} · " + (f"{sut.model_source_name()}{sampling}: real variability, it changes "
                                               "from run to run\n" if live else
                                               f"simulated variability: {noise:.0%} of trials pick a wrong label\n"))
        rows = pass_k(k, noise, live)
        for cid, trials in rows:
            print(f"  {cid}  {''.join('✓' if t else '✗' for t in trials)}   pass@{k} {'yes' if any(trials) else 'no ':<3}  "
                  f"pass^{k} {'yes' if all(trials) else 'no'}")
        n = len(rows)
        print(f"\n  pass@{k} (worked at least once: capability)  {sum(any(t) for _, t in rows)}/{n}")
        print(f"  pass^{k} (worked every time: reliability)    {sum(all(t) for _, t in rows)}/{n}")
    elif command == "args":
        show_arguments()
    elif command == "analyse":
        sys.exit(analysis.main(args[1:]))
    elif command == "promote":
        trace = next(t for t in read_jsonl("traces.jsonl") if t["trace_id"] == args[1])
        case = promote(trace, opt("--label", "refund"), opt("--priority", "normal"), opt("--id", "tri-010"))
        print(f"Trace {trace['trace_id']} ({trace['feedback']}): {trace['note']}\n")
        print("New golden case (append to data/golden.jsonl):")
        print("  " + json.dumps(case))
        checks = grade(case, version, live)
        failed = "; ".join(f"{c.name}: {c.detail}" for c in checks if not c.passed)
        print(f"\nAgainst sut {version}: {'PASS' if not failed else 'FAIL  ' + failed}")
        if failed:
            print("It fails until the bug is fixed. That's the point: it stays in the set as a regression test.")
    else:
        raise SystemExit(f"unknown command '{command}'")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
