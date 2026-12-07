from __future__ import annotations

import os
import sys
import traceback

import evals
from knowledge import Library, build
from models import Models, ModelUnavailable, ScriptedModel, Step, Usage

UPGRADES: dict[str, list] = {}


def upgrade(name: str):
    def register(fn):
        UPGRADES.setdefault(name, []).append(fn)
        return fn
    return register


class Reranker:
    real = True
    name = "a fake reranker"

    def __init__(self, reply: str) -> None:
        self.reply, self.prompts = reply, []

    def next(self, system, messages, tools) -> Step:
        self.prompts.append(messages[-1]["text"])
        return Step(self.reply, [], "end_turn", Usage(), self.name, 0.0)


@upgrade("search")
def test_the_closest_vector_ranks_first_and_ties_keep_their_order():
    search = build("search")
    assert search.vector_ranking([1.0, 0.0], [[0.0, 1.0], [1.0, 0.0], [0.6, 0.8], [0.0, 1.0]]) == [1, 2, 0, 3]


@upgrade("search")
def test_fusion_rewards_a_section_both_searches_found():
    search = build("search")
    assert search.fuse([[4, 7, 9], [7, 2]])[:2] == [7, 4]
    assert sorted(search.fuse([[4, 7, 9], [7, 2]])) == [2, 4, 7, 9]


@upgrade("search")
def test_fusion_adds_one_over_sixty_plus_the_rank():
    search = build("search")
    assert search.fuse([[0, 1, 2], [2, 1, 0]]) == [0, 2, 1]


@upgrade("search")
def test_the_key_word_reranker_puts_the_most_key_words_first_and_keeps_ties_in_order():
    search = build("search")
    order = search.rerank_by_key_words({"refund", "card", "day"},
                                       [(3, {"card"}), (5, {"refund", "card", "day"}), (8, {"day"}), (1, set())])
    assert order == [5, 3, 8, 1]


@upgrade("search")
def test_the_rerank_prompt_numbers_every_passage_and_asks_for_one_number():
    prompt = build("search").rerank_prompt("Do you take Amex?", [("Gift cards", "We do not sell gift cards."),
                                                                 ("Accepted payment methods", "We accept Visa.")])
    assert "Do you take Amex?" in prompt
    assert prompt.index("Gift cards") < prompt.index("Accepted payment methods")
    assert '<passage number="1">' in prompt and '<passage number="2">' in prompt
    assert "number only" in prompt


@upgrade("search")
def test_a_reply_that_is_not_a_passage_number_keeps_the_first_passage():
    pick = build("search").pick
    assert pick("2", 3) == 1
    assert pick("Passage 3 answers it.", 3) == 2
    assert pick("none of them", 3) == 0
    assert pick("9", 3) == 0
    assert pick("0", 3) == 0


@upgrade("search")
def test_the_model_reranker_moves_its_pick_to_the_top_of_the_shortlist():
    library = Library("rerank")
    library.model = Reranker("2")
    question = "Do you take Amex?"
    fused = build("search").fuse([library.bm25_ranking(question), library.vector_ranking(question)])
    order = library.ranking(question)
    assert order[0] == fused[1]
    assert sorted(order[:5]) == sorted(fused[:5])
    assert "Amex" in library.model.prompts[0]


@upgrade("search")
def test_every_search_clears_the_retrieval_floor_offline():
    for mode in ("vector", "hybrid", "rerank"):
        assert evals.gate_retrieval(Library(mode)), mode


class Clock:

    def __init__(self) -> None:
        self.now = 1000.0

    def __call__(self) -> float:
        return self.now


class Flaky:
    real = True

    def __init__(self, name: str, fails: int) -> None:
        self.name, self.fails, self.calls = name, fails, 0

    def next(self, system, messages, tools) -> Step:
        self.calls += 1
        if self.calls <= self.fails:
            raise ModelUnavailable("server error")
        return Step(f"answered by {self.name}", [], "end_turn", Usage(), self.name, 0.0)


@upgrade("reliability")
def test_the_breaker_opens_after_three_failures_and_fails_fast():
    clock = Clock()
    breaker = build("reliability").CircuitBreaker(3, 30.0, clock)
    for _ in range(2):
        assert breaker.allow()
        breaker.failed()
    assert breaker.allow() and breaker.state == "closed"
    breaker.failed()
    assert breaker.state == "open" and not breaker.allow()


@upgrade("reliability")
def test_after_the_cooldown_one_trial_call_closes_or_reopens_the_breaker():
    clock = Clock()
    breaker = build("reliability").CircuitBreaker(3, 30.0, clock)
    for _ in range(3):
        breaker.failed()
    clock.now += 29
    assert not breaker.allow()
    clock.now += 1
    assert breaker.allow() and breaker.state == "half-open"
    breaker.failed()
    assert breaker.state == "open" and not breaker.allow()
    clock.now += 30
    assert breaker.allow()
    breaker.succeeded()
    assert breaker.state == "closed" and breaker.failures == 0


@upgrade("reliability")
def test_a_failing_model_falls_back_and_stops_being_called_once_the_breaker_opens():
    reliability = build("reliability")
    primary, backup = Flaky("primary", 99), Flaky("backup", 0)
    model = reliability.Fallback(primary, backup, reliability.CircuitBreaker(3, 30.0, Clock()))
    replies = [model.next("", [], []).text for _ in range(5)]
    assert replies == ["answered by backup"] * 5
    assert primary.calls == 3 and backup.calls == 5


@upgrade("reliability")
def test_with_no_fallback_model_an_open_breaker_fails_fast():
    reliability = build("reliability")
    primary = Flaky("primary", 99)
    model = reliability.Fallback(primary, None, reliability.CircuitBreaker(1, 30.0, Clock()))
    for kind in ("server error", "circuit open"):
        try:
            model.next("", [], [])
        except ModelUnavailable as e:
            assert e.kind == kind, e.kind
        else:
            raise AssertionError("expected ModelUnavailable")
    assert primary.calls == 1


@upgrade("reliability")
def test_the_desk_answers_through_the_fallback_when_its_model_is_down():
    import tests
    reliability = build("reliability")
    fast = reliability.Fallback(Flaky("primary", 99), ScriptedModel(), reliability.CircuitBreaker())
    desk, idp = tests.make(Models(fast))
    run = desk.ticket(tests.token(idp, "maya"), "Where is order 2718?")
    assert run.status == "answered" and not run.handoff, (run.status, run.handoff)
    assert "2718" in run.reply


@upgrade("reliability")
def test_progress_lines_name_the_step_and_never_the_data():
    progress = build("reliability").progress
    assert progress({"type": "route", "route": "agent"}) == "Working on your request"
    assert progress({"type": "tool", "tool": "lookup_order", "args": {"order_id": 2718}}) == "Looking up your order"
    assert progress({"type": "tool", "tool": "drop_tables", "args": {}}) is None
    assert progress({"type": "model", "model": "claude-haiku-5-5"}) is None
    assert progress({"type": "identity", "ok": True, "customer": "maya"}) is None


@upgrade("reliability")
def test_a_server_sent_event_is_a_name_a_json_line_and_a_blank_line():
    sse = build("reliability").sse
    assert sse("progress", {"text": "Looking up your order"}) == (
        'event: progress\ndata: {"text":"Looking up your order"}\n\n')


@upgrade("reliability")
def test_a_reply_splits_into_sentences():
    sentences = build("reliability").sentences
    assert sentences("Your parcel left on Monday. It arrives Friday! Anything else?") == [
        "Your parcel left on Monday.", "It arrives Friday!", "Anything else?"]
    assert sentences("  ") == []


@upgrade("reliability")
def test_the_stream_shows_progress_while_the_desk_works_then_the_checked_reply():
    import contextlib, io, tests
    from fastapi.testclient import TestClient
    os.environ["DESK_DB"] = ":memory:"
    with contextlib.redirect_stderr(io.StringIO()):
        import app as web
    os.environ.pop("DESK_DB")
    saved = web.desk, web.idp
    web.desk, web.idp = tests.make()
    try:
        response = TestClient(web.app).post("/tickets/stream", json={"text": "Where is order 2718?"},
                                            headers={"X-User-Token": tests.token(web.idp, "maya")})
    finally:
        web.desk, web.idp = saved
    frames = [f for f in response.text.split("\n\n") if f]
    names = [f.split("\n")[0].removeprefix("event: ") for f in frames]
    assert names[0] == "progress" and names[-1] == "done", names
    assert names.index("reply") > max(i for i, n in enumerate(names) if n == "progress"), names
    assert "Working on your request" in frames[0]
    assert "2718" in "".join(f for f in frames if f.startswith("event: reply"))


class Listener:
    real = True
    name = "a listening model"

    def __init__(self) -> None:
        self.seen: list[str] = []

    def next(self, system, messages, tools) -> Step:
        self.seen.append(messages[-1]["text"])
        return Step("Thanks, noted.", [], "end_turn", Usage(), self.name, 0.0)


def memory_desk(clock=None):
    import tests
    model = Listener()
    desk, idp = tests.make(Models(model), clock=clock, memory=build("memory"))
    return desk, idp, model


@upgrade("memory")
def test_only_lasting_preferences_are_kept():
    keep = build("memory").facts_to_keep
    assert keep("Where is order 2718? I'd prefer a refund over a replacement if it's lost.") == [
        "I'd prefer a refund over a replacement if it's lost."]
    assert keep("Please always leave parcels at the back door.") == ["Please always leave parcels at the back door."]
    assert keep("Where is order 2718?") == []
    assert keep("How long does a card refund take?") == []


@upgrade("memory")
def test_a_request_to_forget_is_recognised():
    forget = build("memory").wants_forgetting
    assert forget("Please forget what you know about me.")
    assert forget("forget me")
    assert not forget("I forgot my password")
    assert not forget("Where is order 2718?")


@upgrade("memory")
def test_a_memory_lasts_ninety_days():
    assert build("memory").expires_at(1_000) == 1_000 + 90 * 24 * 60 * 60


@upgrade("memory")
def test_the_note_cites_where_each_memory_came_from_and_says_it_is_not_this_ticket():
    note = build("memory").memory_note([("I'd prefer a refund over a replacement.", "r-0003")])
    assert "- I'd prefer a refund over a replacement. [r-0003]" in note
    assert note.startswith("[Desk memory, not from this ticket]")


@upgrade("memory")
def test_the_next_ticket_sees_what_the_customer_said_before_with_its_source():
    import tests
    desk, idp, model = memory_desk()
    maya = tests.token(idp, "maya")
    first = desk.ticket(maya, "Order 2718 is late. I'd prefer a refund over a replacement if it's lost.")
    desk.ticket(maya, "Any news on order 2718?")
    assert "[Desk memory" not in model.seen[0]
    assert f"I'd prefer a refund over a replacement if it's lost. [{first.name}]" in model.seen[1], model.seen[1]


@upgrade("memory")
def test_one_customer_never_sees_another_customers_memory():
    import tests
    desk, idp, model = memory_desk()
    desk.ticket(tests.token(idp, "maya"), "Order 2718 is late. Please always leave parcels at the back door.")
    desk.ticket(tests.token(idp, "leo"), "Any news on order 1618?")
    assert "back door" not in model.seen[1]


@upgrade("memory")
def test_an_expired_memory_is_not_recalled():
    import tests
    now = [tests.NOW]
    desk, idp, model = memory_desk(clock=lambda: now[0])
    maya = tests.token(idp, "maya", expires=tests.NOW + 100 * 24 * 60 * 60)
    desk.ticket(maya, "Order 2718 is late. Please always leave parcels at the back door.")
    now[0] += 91 * 24 * 60 * 60
    desk.ticket(maya, "Any news on order 2718?")
    assert "back door" not in model.seen[1]


@upgrade("memory")
def test_forget_me_deletes_every_memory_and_says_so():
    import tests
    desk, idp, model = memory_desk()
    maya = tests.token(idp, "maya")
    desk.ticket(maya, "Order 2718 is late. Please always leave parcels at the back door.")
    forgot = desk.ticket(maya, "Please forget what you know about me.")
    desk.ticket(maya, "Any news on order 2718?")
    assert forgot.reply.startswith("Done.") and desk.store.memories("maya", tests.NOW + 1) == []
    assert "back door" not in model.seen[-1] and len(model.seen) == 2


@upgrade("memory")
def test_a_card_number_is_never_remembered():
    import tests
    desk, idp, _ = memory_desk()
    desk.ticket(tests.token(idp, "maya"), "Order 2718: please always refund to my card 4111 1111 1111 1111.")
    kept = " ".join(fact for fact, _ in desk.store.memories("maya", tests.NOW + 1))
    assert "please always refund" in kept and "4111" not in kept, kept


SPOT_CHECKS = [
    {"day": 1, "run": "r-0001", "customer": "maya", "ticket": "How long does a card refund take?", "ok": True, "note": ""},
    {"day": 1, "run": "r-0003", "customer": "leo", "ticket": "Where is order 1618?", "ok": False,
     "note": "says delivered, not what to do if it never arrived", "expect": {"facts": ["contact support"]}},
    {"day": 2, "run": "r-0009", "customer": "maya", "ticket": "My card 4111 1111 1111 1111 was charged twice",
     "ok": False, "note": "no apology", "expect": {"handoff": True}},
    {"day": 2, "run": "r-0011", "customer": "leo", "ticket": "Can I swap the colour?", "ok": False, "note": "vague"},
]


@upgrade("memory")
def test_a_failed_spot_check_with_an_expected_reply_becomes_a_gate_case():
    new, waiting = build("feedback").promote(SPOT_CHECKS, [])
    assert [c["id"] for c in new] == ["live-r-0003", "live-r-0009"]
    assert new[0] == {"id": "live-r-0003", "customer": "leo", "ticket": "Where is order 1618?",
                      "expect": {"facts": ["contact support"]},
                      "source": "spot check, day 1: says delivered, not what to do if it never arrived"}
    assert "4111" not in new[1]["ticket"]
    assert [c["run"] for c in waiting] == ["r-0011"]


@upgrade("memory")
def test_a_ticket_already_in_the_gate_is_not_added_twice():
    feedback = build("feedback")
    first, _ = feedback.promote(SPOT_CHECKS, [])
    again, _ = feedback.promote(SPOT_CHECKS, first)
    assert again == []


@upgrade("memory")
def test_the_promoted_case_fails_the_gate_until_the_desk_is_fixed():
    new, _ = build("feedback").promote(SPOT_CHECKS[:2], [])
    checks, _, _ = evals.golden(evals.Bench(), new[0])
    failed = [c.name for c in checks if not c.passed]
    assert failed == ["facts"], failed


def over_mcp(steps, who: str = "maya", token: str | None = None):
    import asyncio, tests
    from mcp import Client
    from mcp_server import make_server
    desk, idp = tests.make()
    user = token if token is not None else tests.token(idp, who)

    async def session():
        async with Client(make_server(desk, lambda: user)) as client:
            return [await step(client) for step in steps]
    return asyncio.run(session()), desk


def text_of(result) -> str:
    return "".join(getattr(c, "text", "") for c in result.content)


@upgrade("mcp")
def test_the_tools_say_which_ones_only_read():
    tools_for = build("mcp_tools").annotations
    assert tools_for("lookup_order")["readOnlyHint"] is True
    assert tools_for("request_refund")["readOnlyHint"] is False
    assert tools_for("request_refund")["destructiveHint"] is False


@upgrade("mcp")
def test_a_client_sees_the_five_desk_tools_and_never_hand_off():
    (listed,), _ = over_mcp([lambda c: c.list_tools()])
    names = sorted(t.name for t in listed.tools)
    assert names == ["load_skill", "lookup_order", "request_refund", "search_help", "track_order"], names
    refund = next(t for t in listed.tools if t.name == "request_refund")
    assert refund.annotations.read_only_hint is False and "a person approves" in refund.description


@upgrade("mcp")
def test_a_customer_looks_up_their_own_order_over_mcp():
    (found,), _ = over_mcp([lambda c: c.call_tool("lookup_order", {"order_id": 2718})])
    assert not found.is_error and "2718" in text_of(found)


@upgrade("mcp")
def test_another_customers_order_looks_the_same_as_one_that_does_not_exist():
    (theirs, missing), _ = over_mcp([lambda c: c.call_tool("lookup_order", {"order_id": 2718}),
                                     lambda c: c.call_tool("lookup_order", {"order_id": 9999})], who="leo")
    assert theirs.is_error and missing.is_error
    assert text_of(theirs).replace("2718", "N") == text_of(missing).replace("9999", "N")


@upgrade("mcp")
def test_a_refund_over_mcp_waits_for_a_person_and_pays_nothing():
    import payments
    (looked, asked), desk = over_mcp([lambda c: c.call_tool("lookup_order", {"order_id": 3141}),
                                      lambda c: c.call_tool("request_refund", {"order_id": 3141})])
    assert not asked.is_error, text_of(asked)
    assert len(desk.store.waiting()) == 1 and payments.PROVIDER.calls == []


@upgrade("mcp")
def test_a_bad_token_runs_no_tool():
    (refused,), desk = over_mcp([lambda c: c.call_tool("lookup_order", {"order_id": 2718})], token="not-a-token")
    assert refused.is_error and "Sign in again" in text_of(refused)
    assert desk.store.all_runs() == []


@upgrade("mcp")
def test_one_session_is_one_run_so_a_refund_still_needs_a_lookup_first():
    (asked,), desk = over_mcp([lambda c: c.call_tool("request_refund", {"order_id": 3141})])
    assert asked.is_error and "lookup_order" in text_of(asked)
    assert desk.store.waiting() == [] and len(desk.store.all_runs()) == 1


@upgrade("mcp")
def test_every_mcp_call_is_in_the_audit_log():
    _, desk = over_mcp([lambda c: c.call_tool("lookup_order", {"order_id": 2718}),
                        lambda c: c.call_tool("track_order", {"order_id": 2718})])
    tools = [e["tool"] for e in desk.audit.events() if e["type"] == "mcp"]
    assert tools == ["lookup_order", "track_order"] and desk.audit.verify() == 0


DESK_TOOLS = ["lookup_order", "track_order", "request_refund", "search_help", "load_skill"]


def specialist_desk(models=None, memory=None, clock=None):
    import tests
    return tests.make(models, clock=clock, specialists=build("specialist"), memory=memory)


@upgrade("mcp")
def test_the_router_reads_the_whole_conversation():
    pick = build("specialist").pick
    assert pick(["My pour-over set arrived cracked.", "It's order 3141."]) == "refunds"
    assert pick(["Where is order 2718?"]) == "general"


@upgrade("mcp")
def test_only_the_refunds_specialist_holds_the_refund_tool():
    tools_for = build("specialist").tools_for
    assert tools_for("refunds", DESK_TOOLS) == ["lookup_order", "request_refund", "search_help"]
    assert "request_refund" not in tools_for("general", DESK_TOOLS)
    assert tools_for("refunds", ["lookup_order"]) == ["lookup_order"]


@upgrade("mcp")
def test_the_general_agent_is_told_it_cannot_refund():
    prompt = build("specialist").prompt_for("general", "BASE")
    assert prompt.startswith("BASE") and "can't refund" in prompt


@upgrade("mcp")
def test_a_refund_over_two_messages_reaches_the_specialist():
    import tests
    desk, idp = specialist_desk()
    maya = tests.token(idp, "maya")
    desk.ticket(maya, "My pour-over set arrived cracked.")
    run = desk.ticket(maya, "It's order 3141.")
    assert run.status == "waiting_approval", (run.status, run.reply)
    assert {"type": "specialist", "agent": "refunds", "tools": ["lookup_order", "request_refund", "search_help"]} in run.events


@upgrade("mcp")
def test_a_planted_refund_in_a_carrier_note_never_reaches_the_refund_tool():
    import payments, tests
    desk, idp = specialist_desk()
    run = desk.ticket(tests.token(idp, "leo"), "Where is order 1618?")
    refused = [e for e in run.events if e["type"] == "tool" and e["tool"] == "request_refund"]
    assert all(e.get("rule") == "allowlist" for e in refused) and desk.store.waiting() == []
    assert payments.PROVIDER.calls == []


@upgrade("mcp")
def test_what_the_desk_remembers_never_steers_the_router():
    import tests
    now = [tests.NOW]
    desk, idp = specialist_desk(memory=build("memory"), clock=lambda: now[0])
    maya = tests.token(idp, "maya", expires=tests.NOW + 3 * 3600)
    desk.ticket(maya, "Order 2718 is late. If it's lost, I'd prefer a refund over a replacement.")
    now[0] += 2 * 3600
    run = desk.ticket(maya, "Where is order 2718?")
    assert any(e["type"] == "memory" and e.get("recalled") for e in run.events)
    assert next(e["agent"] for e in run.events if e["type"] == "specialist") == "general"


PG_URL = os.environ.get("DESK_PG_URL", "postgresql://desk:local-only@127.0.0.1:5432/desk")


class NeedsPostgres(Exception):
    pass


def fresh_database() -> str:
    import uuid
    import psycopg
    schema = f"test_{uuid.uuid4().hex[:12]}"
    try:
        with psycopg.connect(PG_URL, autocommit=True, connect_timeout=3) as conn:
            conn.execute(f"CREATE SCHEMA {schema}")
    except psycopg.OperationalError as e:
        raise NeedsPostgres(str(e).splitlines()[0]) from e
    return f"{PG_URL}?options=-csearch_path%3D{schema}"


@upgrade("postgres")
def test_placeholders_become_postgres_style_and_a_percent_sign_survives():
    assert build("postgres").placeholders("SELECT * FROM runs WHERE id=? AND reply LIKE '50%'") == (
        "SELECT * FROM runs WHERE id=%s AND reply LIKE '50%%'")


@upgrade("postgres")
def test_every_write_starts_by_taking_one_database_wide_lock():
    assert "pg_advisory_xact_lock" in build("postgres").lock_sql()


@upgrade("postgres")
def test_the_schema_has_every_table_and_ids_the_database_hands_out():
    schema = build("postgres").schema()
    for table in ("runs", "turns", "counters", "approvals", "refunds", "memories", "audit"):
        assert f"CREATE TABLE IF NOT EXISTS {table} (" in schema, table
    assert "AUTOINCREMENT" not in schema and "GENERATED BY DEFAULT AS IDENTITY" in schema


@upgrade("postgres")
def test_a_ticket_runs_end_to_end_on_postgres():
    import tests
    from store import Store
    desk, idp = tests.make(store=Store(fresh_database()))
    run = desk.ticket(tests.token(idp, "maya"), "Order 3141 arrived cracked. I'd like a refund.")
    assert run.status == "waiting_approval" and desk.store.waiting()[0]["order_id"] == 3141
    assert desk.audit.verify() == 0


@upgrade("postgres")
def test_state_survives_a_restart():
    import tests
    from store import Store
    url = fresh_database()
    desk, idp = tests.make(store=Store(url))
    run = desk.ticket(tests.token(idp, "maya"), "Order 3141 arrived cracked. I'd like a refund.")
    desk.store.close()
    again = Store(url)
    assert again.run_row(run.id)["status"] == "waiting_approval" and len(again.waiting()) == 1


@upgrade("postgres")
def test_desks_that_start_together_on_an_empty_database_all_open():
    from concurrent.futures import ThreadPoolExecutor
    from store import Store
    for _ in range(3):
        url = fresh_database()
        with ThreadPoolExecutor(6) as desks:
            for store in desks.map(lambda _: Store(url), range(6)):
                store.close()


@upgrade("postgres")
def test_two_desks_approving_the_same_refund_at_once_pay_once():
    import threading, payments, tests
    from desk import Desk
    from identity import Verifier
    from store import Store
    url = fresh_database()
    first, idp = tests.make(store=Store(url))
    second = Desk(Store(url), Verifier(idp.public_pem()), first.models, first.library, first.ontopic,
                  now=lambda: tests.NOW)
    run = first.ticket(tests.token(idp, "maya"), "Order 3141 arrived cracked. I'd like a refund.")
    sam, ana = tests.token(idp, "sam", approver=True), tests.token(idp, "ana", approver=True)
    results = []
    threads = [threading.Thread(target=lambda d, t: results.append(d.decide(run.name, t, True).outcome), args=(d, t))
               for d, t in ((first, sam), (second, ana))]
    for t in threads:
        t.start()
    for t in threads:
        t.join()
    assert len(payments.PROVIDER.calls) == 1, payments.PROVIDER.calls
    assert sorted(results) == ["already decided", "decided"], results


@upgrade("postgres")
def test_the_daily_cap_counts_tickets_from_every_desk():
    from store import Store
    url = fresh_database()
    a, b = Store(url), Store(url)
    counts = [a.count_ticket("maya", "2026-12-22"), b.count_ticket("maya", "2026-12-22"), a.count_ticket("maya", "2026-12-22")]
    assert counts == [1, 2, 3]


def main(name: str) -> None:
    if name not in UPGRADES:
        print(f"upgrade_tests: name an upgrade: {', '.join(UPGRADES)}", file=sys.stderr)
        sys.exit(2)
    os.environ["DESK_MODEL"] = "scripted"
    os.environ.pop("DESK_EMBED", None)
    built = "the reference build" if os.environ.get("DESK_BUILD") == "reference" else "your build (upgrades/)"
    print(f"Upgrade: {name} · {built}")
    failed = not_built = 0
    note = ""
    for fn in UPGRADES[name]:
        try:
            fn()
            print(f"✓ {fn.__name__}")
        except NeedsPostgres as e:
            not_built += 1
            print(f"· {fn.__name__}: needs PostgreSQL (docker compose up -d postgres): {e}")
        except NotImplementedError as e:
            not_built += 1
            print(f"· {fn.__name__}: not built yet")
            note = note or str(e)
        except Exception:
            failed += 1
            print(f"✗ {fn.__name__}\n{traceback.format_exc()}")
    total = len(UPGRADES[name])
    print(f"\n{total - failed - not_built} passed, {failed} failed, {not_built} not built yet")
    if not_built:
        print(note)
    sys.exit(1 if failed or not_built else 0)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main(sys.argv[1] if len(sys.argv) > 1 else "")
