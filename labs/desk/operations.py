from concurrent.futures import ThreadPoolExecutor
import json
import math
import re
import subprocess
import sys
import tempfile
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent


def check(ok, message):
    if not ok:
        raise ValueError(message)


def supplier(text):
    records = {}
    pending = None
    for page, block in enumerate(text.split("\f"), 1):
        for line in block.splitlines():
            fields = line.split()
            if not fields or fields[0] in {"Ladle", "Model", "Supplier"}:
                continue
            start = page
            if pending:
                start, partial = pending
                fields = partial + fields
                pending = None
            if len(fields) == 2 and fields[0].startswith("KTL-"):
                pending = page, fields
                continue
            check(len(fields) == 4, "incomplete row")
            code, induction, litres, unit = fields
            check(code not in records and re.fullmatch(r"KTL-\d+", code), "conflicting model")
            check(induction in {"yes", "no"} and unit == "L" and float(litres) > 0, "invalid value")
            records[code] = f"{code} induction {induction}, {litres} L (pages {start}-{page})"
    check(not pending, "missing continuation")
    return records


def event(path, **data):
    with path.open("a", encoding="utf8") as out:
        print(json.dumps(data), file=out)


def read(path):
    return [json.loads(line) for line in path.read_text().splitlines()]


def refund(path, ticket, crash):
    if not any(e.get("paid") == ticket for e in read(path)):
        event(path, paid=ticket, cents=4295)
    if crash:
        sys.exit(23)
    event(path, done=ticket)


def publish(path, version, rows):
    keys = [(r["shop"], r["topic"]) for r in rows]
    check(len(keys) == len(set(keys)), "conflicting policies")
    check(len(set(r["id"] for r in rows)) == len(rows), "duplicate passage")
    check(all(r["text"].strip() and r["shop"] for r in rows), "empty passage")
    check(all(e.get("version") != version for e in read(path)), "version reused")
    event(path, version=version, rows=rows)
    activate(path, version)


def activate(path, version):
    check(any(e.get("version") == version for e in read(path)), "unknown version")
    event(path, active=version)


def current(path):
    entries = read(path)
    version = next(e["active"] for e in reversed(entries) if "active" in e)
    return next(e for e in entries if e.get("version") == version)


def execute(command, requests):
    payload = "".join(json.dumps(r) + "\n" for r in requests)
    start = time.perf_counter()
    output = subprocess.run(command, input=payload, text=True, capture_output=True, timeout=30)
    if output.returncode:
        raise RuntimeError(output.stderr[:400])
    replies = [json.loads(line) for line in output.stdout.splitlines()]
    check(len(replies) == len(requests), "missing replies")
    return replies, time.perf_counter() - start


def benchmark(command, requests):
    def batch(part):
        samples = []
        with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as worker:
            for req in part:
                start = time.perf_counter_ns()
                print(json.dumps(req), file=worker.stdin, flush=True)
                reply = json.loads(worker.stdout.readline())
                samples.append((time.perf_counter_ns() - start) / 1_000_000)
                expected = "loom-21" if req["shop"] == "loom" else "tin-14"
                check(reply["ids"][0] == expected, "cross-shop reply under load")
            worker.stdin.close()
            check(worker.wait(timeout=30) == 0, "worker failed")
        return samples

    with ThreadPoolExecutor(max_workers=4) as pool:
        times = sorted(t for part in pool.map(batch, [requests[i:i+50] for i in range(0, len(requests), 50)]) for t in part)
    check(len(times) == len(requests), "lost request")
    print("4 workers, measured p95", round(times[math.ceil(.95 * len(times)) - 1], 3), "ms")


def run(commands):
    text = subprocess.check_output(["pdftotext", "-layout", str(HERE / "supplier.pdf"), "-"], text=True)
    products = supplier(text)
    check(products["KTL-840"] == "KTL-840 induction yes, 1.7 L (pages 1-2)", "bad page citation")
    for bad in (text.split("\f")[0], text + text):
        try:
            supplier(bad)
        except ValueError:
            continue
        raise ValueError("bad supplier sheet accepted")
    print(products["KTL-840"])
    path = Path(tempfile.mkdtemp(prefix="desk-replay-")) / "events.jsonl"
    print("Synthetic event log", path)
    event(path, ticket="T3141", state="accepted")
    a = dict(shop="loom", topic="returns", id="loom-30", text="Return window is 30 days.")
    b = dict(shop="tin", topic="returns", id="tin-14", text="Return window is 14 days.")
    stock = [dict(shop="loom", topic=k, id=k, text=v) for k, v in products.items()]
    publish(path, "v1", [a, b] + stock)
    changed = dict(a, id="loom-21", text="Return window is 21 days.")
    try:
        publish(path, "broken", [a, changed, b])
    except ValueError as error:
        check(str(error) == "conflicting policies", error)
    else:
        raise ValueError("conflict published")
    check(current(path)["version"] == "v1", "failed publish changed live version")

    def ask(shop, delay=0, query="return window"):
        return dict(current(path), shop=shop, query=query, delay=delay, budget=40)

    requests = [ask("loom"), ask("tin"), ask("loom"), ask("unknown"), ask("loom", query="KTL-840 induction")]
    publish(path, "v2", [changed, b] + stock)
    requests.append(ask("loom"))
    publish(path, "v3", [b])
    requests.append(ask("loom"))
    activate(path, "v2")
    requests.append(ask("loom"))
    expected = ["loom-30", "tin-14", "loom-30", "-", "KTL-840", "loom-21", "-", "loom-21"]
    baseline = None
    for label, command in commands:
        replies, _ = execute(command, requests)
        for req, reply, top in zip(requests, replies, expected):
            allowed = {r["id"] for r in req["rows"] if r["shop"] == req["shop"]}
            check(set(reply["ids"]) <= allowed, "foreign passage")
            check((reply["ids"] or ["-"])[0] == top, f"{label} expected {top}, got {reply}")
        check(replies[2]["cached"] and not replies[5]["cached"], "cache scope")
        check(baseline is None or baseline == replies, "language mismatch")
        baseline = replies
        restarted, _ = execute(command, [ask("loom")])
        check(not restarted[0]["cached"] and restarted[0]["ids"][0] == "loom-21", "restart")
        burst = [ask("loom" if i % 2 else "tin", 90 if i % 5 == 0 else 10) for i in range(200)]
        results, seconds = execute(command, burst)
        check(sum(r["fallback"] for r in results) == 40, "deadline")
        for req, reply in zip(burst, results):
            check(reply["ids"][0] == ("loom-21" if req["shop"] == "loom" else "tin-14"), "stale answer")
        benchmark(command, burst)
        times = [min(r["delay"], r["budget"]) for r in burst]
        print(label, "200 replies, 40 fallbacks, simulated p95", sorted(times)[math.ceil(.95 * len(times))-1],
              "ms, elapsed", round(seconds, 3), "seconds including startup")
    worker = [sys.executable, str(Path(__file__).resolve()), "--worker", str(path), "T3141"]
    check(subprocess.run(worker + ["crash"]).returncode == 23, "worker should stop after payment")
    check(not any(e.get("done") for e in read(path)), "unexpected acknowledgement")
    subprocess.run(worker + ["resume"], check=True)
    trace = [e for e in read(path) if "T3141" in e.values()]
    check(sum(e.get("cents", 0) for e in trace) == 4295 and trace[-1].get("done") == "T3141", "duplicate")
    print("T3141 accepted, paid 4295 cents, worker stopped, retry acknowledged, one payment")


if __name__ == "__main__":
    if sys.argv[1:2] == ["--worker"]:
        refund(Path(sys.argv[2]), sys.argv[3], sys.argv[4] == "crash")
    else:
        run([("Python", [sys.executable, "-B", str(HERE / "python/lab.py"), "--stream"]),
             ("C#", ["dotnet", str(HERE / "csharp/bin/Debug/net11.0/Desk.dll"), "--stream"])])
