from __future__ import annotations

import heapq
from collections import deque
from dataclasses import dataclass, field, replace

SECOND = 1_000
MINUTE = 60 * SECOND
HOUR = 60 * MINUTE
WORKERS = 2
RESTART_AT, RESTART_FOR = 19 * MINUTE, 30 * SECOND
OVERLOAD_FROM, OVERLOAD_TO = 30 * MINUTE, 31 * MINUTE + 30 * SECOND
LATENCY_BUDGET = 8_000
COST_BUDGET = 2_000_000
CHATTY, CHATTY_TICKETS = "leo", 60


class Rng:

    def __init__(self, seed: int) -> None:
        self.state = seed

    def below(self, n: int) -> int:
        self.state = (self.state * 6364136223846793005 + 1442695040888963407) & 0xFFFFFFFFFFFFFFFF
        return (self.state >> 33) % n


@dataclass(frozen=True)
class Model:
    """Example limits and prices, small on purpose (like section 9's budget table: an example, not a price list)."""
    name: str
    rpm: int
    itpm: int
    otpm: int
    price_in: int
    price_out: int
    latency: int
    spread: int


SMART = Model("smart", 80, 120_000, 20_000, 300, 1_500, 1_000, 900)
FAST = Model("fast", 100, 200_000, 20_000, 100, 500, 400, 400)


@dataclass(frozen=True)
class Call:
    role: str
    model: Model
    input: int
    prefix: int
    output: int
    refund: bool = False


PLAN = Call("supervisor plans", SMART, 2_000, 1_600, 250)
REFUND = Call("refunds specialist", SMART, 2_000, 1_600, 250, refund=True)
SHIP = Call("shipping specialist", SMART, 2_000, 1_600, 250)
REPLY = Call("supervisor replies", SMART, 2_000, 1_600, 250)
REPLAN = Call("supervisor replans", SMART, 2_000, 1_600, 250)
ANSWER = Call("fast model answers", FAST, 1_200, 1_000, 150)


@dataclass
class Ticket:
    id: int
    customer: str
    arrival: int
    hard: bool
    plan: list[Call] = field(default_factory=list)
    step: int = 0
    attempts: int = 0
    replanned: bool = False
    done_at: int = -1
    failed: bool = False
    waiting: bool = False
    active: bool = False


def sale_tickets(seed: int = 17) -> list[Ticket]:
    rng = Rng(seed)
    raw = []
    for i in range(340):
        arrival = rng.below(10 * MINUTE) if rng.below(10) < 4 else rng.below(HOUR)
        raw.append((arrival, f"c{i + 1:03}", rng.below(100) < 45))
    raw += [(2 * MINUTE + i * SECOND, CHATTY, False) for i in range(CHATTY_TICKETS)]
    raw.sort(key=lambda r: (r[0], r[1]))
    return [Ticket(n + 1, customer, arrival, hard) for n, (arrival, customer, hard) in enumerate(raw)]


@dataclass(frozen=True)
class Setup:
    queue: bool = False
    bucket: bool = False
    jitter: bool = False
    fair: bool = False
    route: bool = False
    durable: bool = False
    cache: str = "off"
    cache_aware: bool = False
    ramp: str = "off"
    spend_cap: int = 0
    stop_on_cap: bool = False


ROWS = [
    ("before: no queue, naive retries", Setup()),
    ("+ queue, 2 tickets at a time", Setup(queue=True)),
    ("+ jitter, retry budget (9.4)", Setup(queue=True, jitter=True)),
    ("+ token buckets at the limits", Setup(queue=True, bucket=True, jitter=True)),
    ("+ fair turns per customer", Setup(queue=True, bucket=True, jitter=True, fair=True)),
    ("+ cheap route, simple (9.9)", Setup(queue=True, bucket=True, jitter=True, fair=True, route=True)),
    ("+ durable state (7)", Setup(queue=True, bucket=True, jitter=True, fair=True, route=True, durable=True)),
]
AFTER = ROWS[-1][1]


class Bucket:

    def __init__(self, limit: int) -> None:
        self.limit, self.cap, self.level, self.at = limit, limit * MINUTE // 6, limit * MINUTE // 6, 0

    def _refill(self, now: int) -> None:
        self.level = min(self.cap, self.level + (now - self.at) * self.limit)
        self.at = now

    def wait(self, now: int, n: int) -> int:
        self._refill(now)
        short = n * MINUTE - self.level
        return 0 if short <= 0 else -(-short // self.limit)

    def take(self, n: int) -> None:
        self.level = max(0, self.level - n * MINUTE)


class Limits:
    def __init__(self, model: Model) -> None:
        self.requests, self.input, self.output = Bucket(model.rpm), Bucket(model.itpm), Bucket(model.otpm)

    def wait(self, now: int, counted: int, output: int) -> int:
        return max(self.requests.wait(now, 1), self.input.wait(now, counted), self.output.wait(now, output))

    def take(self, counted: int, output: int) -> None:
        self.requests.take(1)
        self.input.take(counted)
        self.output.take(output)


QUIET, RAMP_STEP = 10, 20


@dataclass
class Error:
    status: int
    code: str
    retry_after: int | None


class Provider:
    def __init__(self, setup: Setup) -> None:
        self.setup, self.rng = setup, Rng(99)
        self.limits = {SMART.name: Limits(SMART), FAST.name: Limits(FAST)}
        self.accepted: dict[tuple[str, int], int] = {}
        self.spent = 0

    def send(self, now: int, call: Call, counted: int, cost: int) -> Error | None:
        s = self.setup
        if s.spend_cap and self.spent >= s.spend_cap:
            return Error(429, "enforced_spend_limit_reached", None)
        if OVERLOAD_FROM <= now < OVERLOAD_TO and call.model is SMART and self.rng.below(2) == 0:
            return Error(529, "overloaded_error", None)
        minute = now // MINUTE
        if s.ramp != "off":
            before = self.accepted.get((call.model.name, minute - 1), QUIET if minute == 0 else 0)
            if self.accepted.get((call.model.name, minute), 0) >= max(QUIET, before) + RAMP_STEP:
                return Error(429, "ramp_limit_exceeded", (minute + 1) * MINUTE - now)
        limits = self.limits[call.model.name]
        wait = limits.wait(now, counted, call.output)
        if wait:
            limits.requests.take(1)
            return Error(429, "rate_limit_exceeded", -(-wait // SECOND) * SECOND)
        limits.take(counted, call.output)
        self.accepted[(call.model.name, minute)] = self.accepted.get((call.model.name, minute), 0) + 1
        self.spent += cost
        return None


@dataclass
class Result:
    tickets: list[Ticket]
    errors_429: int = 0
    ramp_429: int = 0
    overloaded: int = 0
    retries: int = 0
    retries_after_cap: int = 0
    calls: int = 0
    spent: int = 0
    refund_twice: int = 0
    peak_queue: int = 0
    peak_in_flight: int = 0
    busiest_ten: int = 0

    def answered(self) -> list[Ticket]:
        return [t for t in self.tickets if t.done_at >= 0]

    def failed(self) -> int:
        return sum(t.failed for t in self.tickets)

    def waiting(self) -> int:
        return sum(t.done_at < 0 and not t.failed for t in self.tickets)

    def in_the_hour(self) -> int:
        return sum(0 <= t.done_at <= HOUR for t in self.tickets)

    def p95(self, who: str = "") -> int:
        mine = [t for t in self.tickets if who != "others" or t.customer != CHATTY]
        times = sorted(t.done_at - t.arrival if t.done_at >= 0 else 1 << 62 for t in mine)
        p = times[(95 * len(times) + 99) // 100 - 1]
        return -1 if p == 1 << 62 else p

    def cost_per_ticket(self) -> int:
        n = len(self.answered())
        return self.spent // n if n else 0


def simulate(setup: Setup, tickets: list[Ticket] | None = None) -> Result:
    tickets = [replace(t) for t in (tickets or sale_tickets())]
    for t in tickets:
        t.plan = plan_for(t, setup)
    out = Result(tickets)
    provider, ours, rng = Provider(setup), {SMART.name: Limits(SMART), FAST.name: Limits(FAST)}, Rng(7)
    events: list[tuple[int, int, str, int, int]] = []
    seq = 0
    state = {"epoch": 0, "free": WORKERS, "restarting": False, "paused": False, "budget": 100, "flying": 0}
    sent: dict[tuple[str, int], int] = {}
    fifo: deque[int] = deque()
    by_customer: dict[str, deque[int]] = {}
    ring: list[str] = []
    held: list[int] = []
    refunded: set[int] = set()
    cache_calls: dict[str, int] = {}

    def at(time: int, kind: str, tid: int = 0) -> None:
        nonlocal seq
        seq += 1
        heapq.heappush(events, (time, seq, kind, tid, state["epoch"]))

    def queued() -> int:
        return len(fifo) + sum(len(q) for q in by_customer.values())

    def enqueue(t: Ticket, front: bool = False) -> None:
        if setup.fair:
            q = by_customer.setdefault(t.customer, deque())
            q.appendleft(t.id) if front else q.append(t.id)
            if t.customer not in ring:
                ring.insert(0, t.customer) if front else ring.append(t.customer)
        else:
            fifo.appendleft(t.id) if front else fifo.append(t.id)
        out.peak_queue = max(out.peak_queue, queued())

    def next_ticket() -> int:
        if not setup.fair:
            return fifo.popleft()
        customer = ring.pop(0)
        tid = by_customer[customer].popleft()
        if by_customer[customer]:
            ring.append(customer)
        return tid

    def dispatch(now: int) -> None:
        while setup.queue and state["free"] > 0 and not state["restarting"] and not state["paused"] and queued():
            state["free"] -= 1
            start(tickets[next_ticket() - 1], now)

    def start(t: Ticket, now: int) -> None:
        t.active = True
        state["flying"] += 1
        out.peak_in_flight = max(out.peak_in_flight, state["flying"])
        at(now, "try", t.id)

    def release(t: Ticket, now: int) -> None:
        t.active = False
        state["flying"] -= 1
        if setup.queue:
            state["free"] += 1
            dispatch(now)

    def counted_input(call: Call, hit: bool) -> tuple[int, int, int]:
        price = call.model.price_in
        if setup.cache == "off":
            return call.input, call.input, call.input * price
        rest = call.input - call.prefix
        if hit:
            cost = rest * price + call.prefix * price // 10
            provider_counts = rest if setup.cache == "uncounted" else call.input
        else:
            cost = rest * price + call.prefix * price * 5 // 4
            provider_counts = call.input
        return provider_counts, provider_counts if setup.cache_aware else call.input, cost

    def try_call(t: Ticket, now: int) -> None:
        call = t.plan[t.step]
        name = call.model.name
        n = cache_calls.get(name, 0)
        hit = n % 5 != 0
        counted, ours_count, input_cost = counted_input(call, hit)
        minute = now // MINUTE
        if setup.bucket:
            wait = ours[name].wait(now, ours_count, call.output)
            if setup.ramp == "stepped":
                before = sent.get((name, minute - 1), QUIET if minute == 0 else 0)
                if sent.get((name, minute), 0) >= max(QUIET, before) + RAMP_STEP:
                    wait = max(wait, (minute + 1) * MINUTE - now)
            if wait:
                at(now + wait, "try", t.id)
                return
            ours[name].take(ours_count, call.output)
        sent[(name, minute)] = sent.get((name, minute), 0) + 1
        cache_calls[name] = n + 1
        if t.attempts == 0:
            state["budget"] = min(100, state["budget"] + 1)
        cost = input_cost + call.output * call.model.price_out
        error = provider.send(now, call, counted, cost)
        if error is None:
            out.calls += 1
            out.spent += cost
            at(now + call.model.latency + rng.below(call.model.spread), "done", t.id)
            return
        on_error(t, error, now)

    def on_error(t: Ticket, error: Error, now: int) -> None:
        if error.status == 529:
            out.overloaded += 1
        else:
            out.errors_429 += 1
            out.ramp_429 += error.code == "ramp_limit_exceeded"
        cap = error.code == "enforced_spend_limit_reached"
        if cap:
            if setup.stop_on_cap:
                state["paused"] = True
                t.waiting, t.attempts = True, 0
                release(t, now)
                return
        if not setup.jitter:
            if t.attempts + 1 < 5:
                t.attempts += 1
                out.retries += 1
                out.retries_after_cap += cap
                at(now + SECOND, "try", t.id)
                return
        elif t.attempts + 1 < 3 and state["budget"] >= 10:
            state["budget"] -= 10
            ceiling = min(8 * SECOND, SECOND // 2 * 2 ** t.attempts)
            delay = max(error.retry_after or 0, rng.below(ceiling + 1))
            t.attempts += 1
            out.retries += 1
            out.retries_after_cap += cap
            at(now + delay, "try", t.id)
            return
        call_failed(t, now)

    def call_failed(t: Ticket, now: int) -> None:
        t.attempts = 0
        if t.plan[0] is PLAN and not t.replanned:
            t.replanned = True
            t.plan.insert(t.step, REPLAN)
            at(now, "try", t.id)
            return
        t.failed = True
        release(t, now)

    def done(t: Ticket, now: int) -> None:
        call = t.plan[t.step]
        if call.refund:
            out.refund_twice += t.id in refunded
            refunded.add(t.id)
        t.step += 1
        t.attempts = 0
        if t.step < len(t.plan):
            at(now, "try", t.id)
            return
        t.done_at = now
        release(t, now)

    def restart(now: int) -> None:
        state["epoch"] += 1
        state["restarting"] = True
        flying = [t for t in tickets if t.active]
        for t in flying:
            t.attempts = 0
            if not setup.durable:
                t.step, t.replanned, t.plan = 0, False, plan_for(t, setup)
        state["flying"] = 0
        for t in reversed(flying):
            t.active = False
            if setup.queue:
                enqueue(t, front=True)
            else:
                held.insert(0, t.id)
        if setup.queue:
            state["free"] = WORKERS
        at(now + RESTART_FOR, "resume")

    for t in tickets:
        at(t.arrival, "arrive", t.id)
    at(RESTART_AT, "restart")
    while events:
        now, _, kind, tid, epoch = heapq.heappop(events)
        t = tickets[tid - 1] if tid else None
        if kind in ("try", "done") and epoch != state["epoch"]:
            continue
        if kind == "arrive":
            if setup.queue:
                enqueue(t)
                dispatch(now)
            elif state["restarting"]:
                held.append(t.id)
            else:
                start(t, now)
        elif kind == "try":
            try_call(t, now)
        elif kind == "done":
            done(t, now)
        elif kind == "restart":
            restart(now)
        elif kind == "resume":
            state["restarting"] = False
            for held_id in held:
                start(tickets[held_id - 1], now)
            held.clear()
            dispatch(now)
    smart = [provider.accepted.get((SMART.name, m), 0) for m in range(max(m for _, m in provider.accepted) + 1)]
    out.busiest_ten = max(sum(smart[m:m + 10]) for m in range(len(smart)))
    return out


def plan_for(t: Ticket, setup: Setup) -> list[Call]:
    if setup.route and not t.hard:
        return [ANSWER]
    return [PLAN, REFUND, SHIP, REPLY] if t.hard else [PLAN, SHIP, REPLY]



def secs(ms: int) -> str:
    if ms < 0:
        return "no reply"
    tenths = (ms + 50) // 100
    return f"{tenths // 10}.{tenths % 10}s"


def dollars(units: int) -> str:
    n = (units + 5_000) // 10_000
    return f"${n // 10_000}.{n % 10_000:04d}"


def tenths(top: int, bottom: int) -> str:
    n = (top * 10 + bottom // 2) // bottom if bottom else 0
    return f"{n // 10}.{n % 10}"


def table(rows: list[tuple[str, Setup]] = ROWS) -> list[str]:
    lines = [f"  {'':<31} {'429s':>5} {'retries':>7} {'failed':>6} {'in 1 h':>6} {'p95':>8} {'p95 others':>10} "
             f"{'$/ticket':>8} {'refund x2':>9}"]
    for title, setup in rows:
        r = simulate(setup)
        lines.append(f"  {title:<31} {r.errors_429:>5} {r.retries:>7} {r.failed():>6} {r.in_the_hour():>6} "
                     f"{secs(r.p95()):>8} {secs(r.p95('others')):>10} {dollars(r.cost_per_ticket()):>8} "
                     f"{r.refund_twice:>9}")
    return lines


def budget_line(r: Result) -> str:
    ok_cost, ok_time = r.cost_per_ticket() <= COST_BUDGET, 0 <= r.p95() <= LATENCY_BUDGET
    return (f"section 9's budget: {dollars(r.cost_per_ticket())} a ticket {'✓' if ok_cost else '✗'} "
            f"(≤ {dollars(COST_BUDGET)}), p95 {secs(r.p95())} {'✓' if ok_time else '✗'} (≤ {secs(LATENCY_BUDGET)})")


def ramp_case() -> list[str]:
    lines = []
    for title, setup in (("send at the full limit from 0:00", replace(AFTER, ramp="burst")),
                         ("start at the quiet rate, +1 step a minute", replace(AFTER, ramp="stepped"))):
        r = simulate(setup)
        lines.append(f"  {title:<42} ramp 429s {r.ramp_429:>3}   retries {r.retries:>3}   p95 {secs(r.p95()):>7}")
    return lines


CACHE_ROWS = [
    ("no prompt cache", replace(AFTER, route=False)),
    ("80% cache hits, our bucket counts every token", replace(AFTER, route=False, cache="uncounted")),
    ("80% cache hits, our bucket counts as Anthropic", replace(AFTER, route=False, cache="uncounted", cache_aware=True)),
    ("80% cache hits, cached tokens count (OpenAI)", replace(AFTER, route=False, cache="counted", cache_aware=True)),
]


def cache_case() -> list[str]:
    lines = [f"  {'':<47} {'calls/min':>9} {'p95':>8} {'$/ticket':>8}"]
    for title, setup in CACHE_ROWS:
        r = simulate(setup)
        lines.append(f"  {title:<47} {tenths(r.busiest_ten, 10):>9} {secs(r.p95()):>8} {dollars(r.cost_per_ticket()):>8}")
    return lines


SPEND_CAP = 300_000_000


def spend_case() -> list[str]:
    lines = []
    for title, setup in (("retry it like any 429", replace(AFTER, spend_cap=SPEND_CAP)),
                         ("never retry it: stop, call a person", replace(AFTER, spend_cap=SPEND_CAP, stop_on_cap=True))):
        r = simulate(setup)
        lines.append(f"  {title:<36} retries after the cap {r.retries_after_cap:>3}   failed {r.failed():>3}   "
                     f"waiting for a person {r.waiting():>3}")
    return lines


def compound() -> list[str]:
    lines = []
    for n in range(1, 11):
        once = (95 ** n * 200 + 100 ** n) // (2 * 100 ** n)
        retried = (9_975 ** n * 2_000 + 10_000 ** n) // (2 * 10_000 ** n)
        lines.append(f"  {n:>2} step{'s' if n > 1 else ' '}  {once // 100}.{once % 100:02d}  {'█' * (once // 5):<19}"
                     f"  one retry a step: {retried // 1000}.{retried % 1000:03d}")
    return lines


def report() -> list[str]:
    out = ["Sale day: 400 tickets in an hour (simulated time, the same numbers every run)", "",
           f"  provider (simulated, per model class): smart {SMART.rpm} RPM, {SMART.itpm:,} ITPM, {SMART.otpm:,} OTPM; "
           f"fast {FAST.rpm} RPM, {FAST.itpm:,} ITPM, {FAST.otpm:,} OTPM",
           f"  340 customers (4 in 10 in the first ten minutes), and {CHATTY}, who sends 60 tickets in one minute",
           "  a deploy restarts the workers at 19:00 (back at 19:30); from 30:00 to 31:30 the provider is overloaded",
           "  for everyone (529, half the smart calls). Failed and unanswered tickets count as no reply in the p95.", ""]
    out += table()
    before, after = simulate(ROWS[0][1]), simulate(AFTER)
    out += ["", f"  most tickets in flight at once: before {before.peak_in_flight}, with the queue {WORKERS}",
            f"  model calls per answered ticket: before {tenths(before.calls, len(before.answered()))}, "
            f"after {tenths(after.calls, len(after.answered()))}",
            f"  before: {budget_line(before)}", f"  after:  {budget_line(after)}", "",
            "== a ramp limit: the same day, after a quiet night (10 requests a minute)"]
    out += ramp_case()
    out += ["", "== prompt caching: every ticket through the supervisor, so the input-token limit binds",
            "   (calls/min: smart calls the provider took, busiest ten minutes)"]
    out += cache_case()
    out += ["", f"== a spend cap: the organisation's limit for the day ({dollars(SPEND_CAP)}) is reached; "
                "the 429 has no retry-after"]
    out += spend_case()
    out += ["", "== compound reliability: every step works 95% of the time"]
    out += compound()
    return out



LOCAL_TICKETS = ["Where is order 2718?", "Order 3141 arrived cracked, can I get a refund?",
                 "How many days do I have to send something back?", "Do you ship the linen throw to Canada?"]
LOCAL_SYSTEM = "You are the support agent for Ladle & Loom, a homeware shop. Answer in one short sentence."


def local_run(count: int = 20, levels: tuple[int, ...] = (1, 2, 4)) -> None:
    import json
    import time
    import urllib.request
    from concurrent.futures import ThreadPoolExecutor

    import building_on  # noqa: F401
    from real_model import BASE_URL, MODEL, available

    if problem := available():
        print(problem)
        return
    print(f"17.3 --local · {count} tickets at once on {MODEL} (local, real timings; yours will differ)")

    def ask(text: str) -> None:
        body = json.dumps({"model": MODEL, "temperature": 0, "max_tokens": 60, "messages": [
            {"role": "system", "content": LOCAL_SYSTEM}, {"role": "user", "content": text}]}).encode()
        request = urllib.request.Request(f"{BASE_URL}/chat/completions", body, {"Content-Type": "application/json"})
        with urllib.request.urlopen(request, timeout=300) as response:
            json.load(response)

    ask(LOCAL_TICKETS[0])
    for level in levels:
        start = time.monotonic()

        def one(i: int) -> int:
            ask(LOCAL_TICKETS[i % len(LOCAL_TICKETS)])
            waited = int((time.monotonic() - start) * 1000)
            print(f"  concurrency {level}  T{i + 1:02}  replied at {secs(waited)}", flush=True)
            return waited

        with ThreadPoolExecutor(max_workers=level) as pool:
            times = sorted(pool.map(one, range(count)))
        total = times[-1]
        print(f"== concurrency {level}: {count} tickets in {secs(total)}, {tenths(count * MINUTE, total)} a minute, "
              f"p95 {secs(times[(95 * count + 99) // 100 - 1])}", flush=True)
