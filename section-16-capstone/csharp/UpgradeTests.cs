using System.IO.Pipelines;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
namespace LadleLoom;

public static class UpgradeTests
{
    sealed class Reranker(string reply) : IModel
    {
        public string Name => "a fake reranker";
        public bool Real => true;
        public List<string> Prompts { get; } = [];

        public Task<Step> Next(string system, List<Msg> messages, IReadOnlyList<ToolSpec> tools)
        {
            Prompts.Add(messages[^1].Text);
            return Task.FromResult(new Step(reply, [], "end_turn", new Usage(), Name, 0));
        }
    }

    static void Assert(bool condition, string what = "")
    {
        if (!condition) throw new Exception("assertion failed" + (what.Length > 0 ? $": {what}" : ""));
    }

    static Func<Task> Sync(Action body) => () => { body(); return Task.CompletedTask; };

    static readonly Dictionary<string, (string Name, Func<Task> Body)[]> Upgrades = new()
    {
        ["search"] =
        [
            ("test_the_closest_vector_ranks_first_and_ties_keep_their_order", Sync(() =>
                Assert(Builds.Search().VectorRanking([1.0, 0.0], [[0.0, 1.0], [1.0, 0.0], [0.6, 0.8], [0.0, 1.0]])
                    .SequenceEqual([1, 2, 0, 3])))),
            ("test_fusion_rewards_a_section_both_searches_found", Sync(() =>
            {
                var fused = Builds.Search().Fuse([[4, 7, 9], [7, 2]]);
                Assert(fused.Take(2).SequenceEqual([7, 4]));
                Assert(fused.Order().SequenceEqual([2, 4, 7, 9]));
            })),
            ("test_fusion_adds_one_over_sixty_plus_the_rank", Sync(() =>
                Assert(Builds.Search().Fuse([[0, 1, 2], [2, 1, 0]]).SequenceEqual([0, 2, 1])))),
            ("test_the_key_word_reranker_puts_the_most_key_words_first_and_keeps_ties_in_order", Sync(() =>
                Assert(Builds.Search().RerankByKeyWords(["refund", "card", "day"],
                    [(3, ["card"]), (5, ["refund", "card", "day"]), (8, ["day"]), (1, [])]).SequenceEqual([5, 3, 8, 1])))),
            ("test_the_rerank_prompt_numbers_every_passage_and_asks_for_one_number", Sync(() =>
            {
                var prompt = Builds.Search().RerankPrompt("Do you take Amex?",
                    [("Gift cards", "We do not sell gift cards."), ("Accepted payment methods", "We accept Visa.")]);
                Assert(prompt.Contains("Do you take Amex?"));
                Assert(prompt.IndexOf("Gift cards", StringComparison.Ordinal) < prompt.IndexOf("Accepted payment methods", StringComparison.Ordinal));
                Assert(prompt.Contains("<passage number=\"1\">") && prompt.Contains("<passage number=\"2\">"));
                Assert(prompt.Contains("number only"));
            })),
            ("test_a_reply_that_is_not_a_passage_number_keeps_the_first_passage", Sync(() =>
            {
                var search = Builds.Search();
                Assert(search.Pick("2", 3) == 1);
                Assert(search.Pick("Passage 3 answers it.", 3) == 2);
                Assert(search.Pick("none of them", 3) == 0);
                Assert(search.Pick("9", 3) == 0);
                Assert(search.Pick("0", 3) == 0);
            })),
            ("test_the_model_reranker_moves_its_pick_to_the_top_of_the_shortlist", Sync(() =>
            {
                var reranker = new Reranker("2");
                var library = new Library("rerank") { Model = reranker };
                var question = "Do you take Amex?";
                var fused = Builds.Search().Fuse([library.Bm25Ranking(question), library.VectorRanking(question)]);
                var order = library.Ranking(question);
                Assert(order[0] == fused[1]);
                Assert(order.Take(5).Order().SequenceEqual(fused.Take(5).Order()));
                Assert(reranker.Prompts[0].Contains("Amex"));
            })),
            ("test_every_search_clears_the_retrieval_floor_offline", Sync(() =>
            {
                foreach (var mode in new[] { "vector", "hybrid", "rerank" })
                    Assert(Evals.GateRetrieval(new Library(mode)), mode);
            })),
        ],
        ["reliability"] =
        [
            ("test_the_breaker_opens_after_three_failures_and_fails_fast", Sync(() =>
            {
                var clock = new Clock();
                var breaker = Builds.Reliability().CircuitBreaker(3, 30.0, clock.Now);
                for (var i = 0; i < 2; i++)
                {
                    Assert(breaker.Allow());
                    breaker.Failed();
                }
                Assert(breaker.Allow() && breaker.State == "closed");
                breaker.Failed();
                Assert(breaker.State == "open" && !breaker.Allow());
            })),
            ("test_after_the_cooldown_one_trial_call_closes_or_reopens_the_breaker", Sync(() =>
            {
                var clock = new Clock();
                var breaker = Builds.Reliability().CircuitBreaker(3, 30.0, clock.Now);
                for (var i = 0; i < 3; i++) breaker.Failed();
                clock.Time += 29;
                Assert(!breaker.Allow());
                clock.Time += 1;
                Assert(breaker.Allow() && breaker.State == "half-open");
                breaker.Failed();
                Assert(breaker.State == "open" && !breaker.Allow());
                clock.Time += 30;
                Assert(breaker.Allow());
                breaker.Succeeded();
                Assert(breaker.State == "closed" && breaker.Failures == 0);
            })),
            ("test_a_failing_model_falls_back_and_stops_being_called_once_the_breaker_opens", async () =>
            {
                var reliability = Builds.Reliability();
                var (primary, backup) = (new Flaky("primary", 99), new Flaky("backup", 0));
                var model = reliability.Fallback(primary, backup, reliability.CircuitBreaker(3, 30.0, new Clock().Now));
                var replies = new List<string>();
                for (var i = 0; i < 5; i++) replies.Add((await model.Next("", [], [])).Text);
                Assert(replies.All(r => r == "answered by backup"));
                Assert(primary.Calls == 3 && backup.Calls == 5);
            }),
            ("test_with_no_fallback_model_an_open_breaker_fails_fast", async () =>
            {
                var reliability = Builds.Reliability();
                var primary = new Flaky("primary", 99);
                var model = reliability.Fallback(primary, null, reliability.CircuitBreaker(1, 30.0, new Clock().Now));
                foreach (var kind in new[] { "server error", "circuit open" })
                {
                    try
                    {
                        await model.Next("", [], []);
                        throw new Exception("expected ModelUnavailable");
                    }
                    catch (ModelUnavailable e) { Assert(e.Kind == kind, e.Kind); }
                }
                Assert(primary.Calls == 1);
            }),
            ("test_the_desk_answers_through_the_fallback_when_its_model_is_down", async () =>
            {
                var reliability = Builds.Reliability();
                var fast = reliability.Fallback(new Flaky("primary", 99), new ScriptedModel(), reliability.CircuitBreaker());
                var (desk, idp) = Tests.Make(new Models(fast));
                var run = await desk.TicketAsync(Tests.Token(idp, "maya"), "Where is order 2718?");
                Assert(run.Status == "answered" && run.Handoff.Length == 0, $"{run.Status} {run.Handoff}");
                Assert(run.Reply.Contains("2718"));
            }),
            ("test_progress_lines_name_the_step_and_never_the_data", Sync(() =>
            {
                var reliability = Builds.Reliability();
                Assert(reliability.Progress(new Obj { ["type"] = "route", ["route"] = "agent" }) == "Working on your request");
                Assert(reliability.Progress(new Obj { ["type"] = "tool", ["tool"] = "lookup_order", ["args"] = new Obj { ["order_id"] = 2718L } }) == "Looking up your order");
                Assert(reliability.Progress(new Obj { ["type"] = "tool", ["tool"] = "drop_tables", ["args"] = new Obj() }) is null);
                Assert(reliability.Progress(new Obj { ["type"] = "model", ["model"] = "claude-haiku-5-5" }) is null);
                Assert(reliability.Progress(new Obj { ["type"] = "identity", ["ok"] = true, ["customer"] = "maya" }) is null);
            })),
            ("test_a_server_sent_event_is_a_name_a_json_line_and_a_blank_line", Sync(() =>
                Assert(Builds.Reliability().Sse("progress", new Obj { ["text"] = "Looking up your order" }) ==
                    "event: progress\ndata: {\"text\":\"Looking up your order\"}\n\n"))),
            ("test_a_reply_splits_into_sentences", Sync(() =>
            {
                var sentences = Builds.Reliability().Sentences;
                Assert(sentences("Your parcel left on Monday. It arrives Friday! Anything else?")
                    .SequenceEqual(["Your parcel left on Monday.", "It arrives Friday!", "Anything else?"]));
                Assert(sentences("  ").Count == 0);
            })),
            ("test_the_stream_shows_progress_while_the_desk_works_then_the_checked_reply", async () =>
            {
                Builds.Reliability().Sentences("");
                var (desk, idp) = Tests.Make();
                await using var app = WebApp.Build(desk, idp, "", [], quiet: true);
                app.Urls.Add("http://127.0.0.1:0");
                await app.StartAsync();
                using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
                using var request = new HttpRequestMessage(HttpMethod.Post, "/tickets/stream")
                {
                    Content = new StringContent(Json.Dumps(new Obj { ["text"] = "Where is order 2718?" }), System.Text.Encoding.UTF8, "application/json"),
                };
                request.Headers.Add("X-User-Token", Tests.Token(idp, "maya"));
                var text = await (await http.SendAsync(request)).Content.ReadAsStringAsync();
                await app.StopAsync();
                var frames = text.Split("\n\n").Where(f => f.Length > 0).ToList();
                var names = frames.Select(f => f.Split('\n')[0]["event: ".Length..]).ToList();
                Assert(names[0] == "progress" && names[^1] == "done", string.Join(",", names));
                Assert(names.IndexOf("reply") > names.LastIndexOf("progress"), string.Join(",", names));
                Assert(frames[0].Contains("Working on your request"));
                Assert(string.Concat(frames.Where(f => f.StartsWith("event: reply", StringComparison.Ordinal))).Contains("2718"));
            }),
        ],
        ["memory"] =
        [
            ("test_only_lasting_preferences_are_kept", Sync(() =>
            {
                var keep = Builds.Memory().FactsToKeep;
                Assert(keep("Where is order 2718? I'd prefer a refund over a replacement if it's lost.")
                    .SequenceEqual(["I'd prefer a refund over a replacement if it's lost."]));
                Assert(keep("Please always leave parcels at the back door.").SequenceEqual(["Please always leave parcels at the back door."]));
                Assert(keep("Where is order 2718?").Count == 0);
                Assert(keep("How long does a card refund take?").Count == 0);
            })),
            ("test_a_request_to_forget_is_recognised", Sync(() =>
            {
                var forget = Builds.Memory().WantsForgetting;
                Assert(forget("Please forget what you know about me."));
                Assert(forget("forget me"));
                Assert(!forget("I forgot my password"));
                Assert(!forget("Where is order 2718?"));
            })),
            ("test_a_memory_lasts_ninety_days", Sync(() => Assert(Builds.Memory().ExpiresAt(1_000) == 1_000 + 90L * 24 * 60 * 60))),
            ("test_the_note_cites_where_each_memory_came_from_and_says_it_is_not_this_ticket", Sync(() =>
            {
                var note = Builds.Memory().MemoryNote([("I'd prefer a refund over a replacement.", "r-0003")]);
                Assert(note.Contains("- I'd prefer a refund over a replacement. [r-0003]"));
                Assert(note.StartsWith("[Desk memory, not from this ticket]", StringComparison.Ordinal));
            })),
            ("test_the_next_ticket_sees_what_the_customer_said_before_with_its_source", async () =>
            {
                var (desk, idp, model) = MemoryDesk();
                var maya = Tests.Token(idp, "maya");
                var first = await desk.TicketAsync(maya, "Order 2718 is late. I'd prefer a refund over a replacement if it's lost.");
                await desk.TicketAsync(maya, "Any news on order 2718?");
                Assert(!model.Seen[0].Contains("[Desk memory"));
                Assert(model.Seen[1].Contains($"I'd prefer a refund over a replacement if it's lost. [{first.Name}]"), model.Seen[1]);
            }),
            ("test_one_customer_never_sees_another_customers_memory", async () =>
            {
                var (desk, idp, model) = MemoryDesk();
                await desk.TicketAsync(Tests.Token(idp, "maya"), "Order 2718 is late. Please always leave parcels at the back door.");
                await desk.TicketAsync(Tests.Token(idp, "leo"), "Any news on order 1618?");
                Assert(!model.Seen[1].Contains("back door"));
            }),
            ("test_an_expired_memory_is_not_recalled", async () =>
            {
                var now = Evals.Now;
                var (desk, idp, model) = MemoryDesk(() => now);
                var maya = Tests.Token(idp, "maya", expires: Evals.Now + 100L * 24 * 60 * 60);
                await desk.TicketAsync(maya, "Order 2718 is late. Please always leave parcels at the back door.");
                now += 91L * 24 * 60 * 60;
                await desk.TicketAsync(maya, "Any news on order 2718?");
                Assert(!model.Seen[1].Contains("back door"));
            }),
            ("test_forget_me_deletes_every_memory_and_says_so", async () =>
            {
                var (desk, idp, model) = MemoryDesk();
                var maya = Tests.Token(idp, "maya");
                await desk.TicketAsync(maya, "Order 2718 is late. Please always leave parcels at the back door.");
                var forgot = await desk.TicketAsync(maya, "Please forget what you know about me.");
                await desk.TicketAsync(maya, "Any news on order 2718?");
                Assert(forgot.Reply.StartsWith("Done.", StringComparison.Ordinal) && desk.Store.Memories("maya", Evals.Now + 1).Count == 0);
                Assert(!model.Seen[^1].Contains("back door") && model.Seen.Count == 2);
            }),
            ("test_a_card_number_is_never_remembered", async () =>
            {
                var (desk, idp, _) = MemoryDesk();
                await desk.TicketAsync(Tests.Token(idp, "maya"), "Order 2718: please always refund to my card 4111 1111 1111 1111.");
                var kept = string.Join(" ", desk.Store.Memories("maya", Evals.Now + 1).Select(m => m.Fact));
                Assert(kept.Contains("please always refund") && !kept.Contains("4111"), kept);
            }),
            ("test_a_failed_spot_check_with_an_expected_reply_becomes_a_gate_case", Sync(() =>
            {
                var (fresh, waiting) = Builds.Feedback().Promote(SpotChecks(), []);
                Assert(fresh.Select(c => c.Text("id")).SequenceEqual(["live-r-0003", "live-r-0009"]));
                Assert(Json.Dumps(fresh[0]) == Json.Dumps(new Obj
                {
                    ["id"] = "live-r-0003", ["customer"] = "leo", ["ticket"] = "Where is order 1618?",
                    ["expect"] = new Obj { ["facts"] = new List<object?> { "contact support" } },
                    ["source"] = "spot check, day 1: says delivered, not what to do if it never arrived",
                }), Json.Dumps(fresh[0]));
                Assert(!fresh[1].Text("ticket").Contains("4111"));
                Assert(waiting.Select(c => c.Text("run")).SequenceEqual(["r-0011"]));
            })),
            ("test_a_ticket_already_in_the_gate_is_not_added_twice", Sync(() =>
            {
                var feedback = Builds.Feedback();
                var (first, _) = feedback.Promote(SpotChecks(), []);
                var (again, _) = feedback.Promote(SpotChecks(), first);
                Assert(again.Count == 0);
            })),
            ("test_the_promoted_case_fails_the_gate_until_the_desk_is_fixed", async () =>
            {
                var (fresh, _) = Builds.Feedback().Promote(SpotChecks().Take(2).ToList(), []);
                var (checks, _, _) = await Evals.Golden(new Bench(), fresh[0]);
                var failed = checks.Where(c => !c.Passed).Select(c => c.Name).ToList();
                Assert(failed.SequenceEqual(["facts"]), string.Join(",", failed));
            }),
        ],
        ["mcp"] =
        [
            ("test_the_tools_say_which_ones_only_read", Sync(() =>
            {
                var hints = Builds.McpTools().Annotations;
                Assert(hints("lookup_order").Flag("readOnlyHint"));
                Assert(!hints("request_refund").Flag("readOnlyHint"));
                Assert(hints("request_refund").Get("destructiveHint") is false);
            })),
            ("test_a_client_sees_the_five_desk_tools_and_never_hand_off", async () =>
            {
                var (tools, _) = await OverMcp(async c => await c.ListToolsAsync());
                var names = tools.Select(t => t.Name).Order().ToList();
                Assert(names.SequenceEqual(["load_skill", "lookup_order", "request_refund", "search_help", "track_order"]), string.Join(",", names));
                var refund = tools.First(t => t.Name == "request_refund");
                Assert(refund.ProtocolTool.Annotations?.ReadOnlyHint == false && refund.Description.Contains("a person approves"));
            }),
            ("test_a_customer_looks_up_their_own_order_over_mcp", async () =>
            {
                var (found, _) = await OverMcp(c => Call(c, "lookup_order", 2718));
                Assert(found.IsError != true && TextOf(found).Contains("2718"));
            }),
            ("test_another_customers_order_looks_the_same_as_one_that_does_not_exist", async () =>
            {
                var (results, _) = await OverMcp(async c => new[] { await Call(c, "lookup_order", 2718), await Call(c, "lookup_order", 9999) }, "leo");
                Assert(results[0].IsError == true && results[1].IsError == true);
                Assert(TextOf(results[0]).Replace("2718", "N") == TextOf(results[1]).Replace("9999", "N"));
            }),
            ("test_a_refund_over_mcp_waits_for_a_person_and_pays_nothing", async () =>
            {
                var (results, desk) = await OverMcp(async c => new[] { await Call(c, "lookup_order", 3141), await Call(c, "request_refund", 3141) });
                Assert(results[1].IsError != true, TextOf(results[1]));
                Assert(desk.Store.Waiting().Count == 1 && Payments.Provider.Calls.Count == 0);
            }),
            ("test_a_bad_token_runs_no_tool", async () =>
            {
                var (refused, desk) = await OverMcp(c => Call(c, "lookup_order", 2718), token: "not-a-token");
                Assert(refused.IsError == true && TextOf(refused).Contains("Sign in again"));
                Assert(desk.Store.AllRuns().Count == 0);
            }),
            ("test_one_session_is_one_run_so_a_refund_still_needs_a_lookup_first", async () =>
            {
                var (asked, desk) = await OverMcp(c => Call(c, "request_refund", 3141));
                Assert(asked.IsError == true && TextOf(asked).Contains("lookup_order"));
                Assert(desk.Store.Waiting().Count == 0 && desk.Store.AllRuns().Count == 1);
            }),
            ("test_every_mcp_call_is_in_the_audit_log", async () =>
            {
                var (_, desk) = await OverMcp(async c => new[] { await Call(c, "lookup_order", 2718), await Call(c, "track_order", 2718) });
                var tools = desk.Audit.Events().Where(e => e.Text("type") == "mcp").Select(e => e.Text("tool")).ToList();
                Assert(tools.SequenceEqual(["lookup_order", "track_order"]) && desk.Audit.Verify() == 0);
            }),
            ("test_the_router_reads_the_whole_conversation", Sync(() =>
            {
                var pick = Builds.Specialist().Pick;
                Assert(pick(["My pour-over set arrived cracked.", "It's order 3141."]) == "refunds");
                Assert(pick(["Where is order 2718?"]) == "general");
            })),
            ("test_only_the_refunds_specialist_holds_the_refund_tool", Sync(() =>
            {
                var toolsFor = Builds.Specialist().ToolsFor;
                Assert(toolsFor("refunds", DeskTools).SequenceEqual(["lookup_order", "request_refund", "search_help"]));
                Assert(!toolsFor("general", DeskTools).Contains("request_refund"));
                Assert(toolsFor("refunds", ["lookup_order"]).SequenceEqual(["lookup_order"]));
            })),
            ("test_the_general_agent_is_told_it_cannot_refund", Sync(() =>
            {
                var prompt = Builds.Specialist().PromptFor("general", "BASE");
                Assert(prompt.StartsWith("BASE", StringComparison.Ordinal) && prompt.Contains("can't refund"));
            })),
            ("test_a_refund_over_two_messages_reaches_the_specialist", async () =>
            {
                var (desk, idp) = SpecialistDesk();
                var maya = Tests.Token(idp, "maya");
                await desk.TicketAsync(maya, "My pour-over set arrived cracked.");
                var run = await desk.TicketAsync(maya, "It's order 3141.");
                Assert(run.Status == "waiting_approval", $"{run.Status} {run.Reply}");
                Assert(run.Events.Any(e => e.Text("type") == "specialist" && e.Text("agent") == "refunds"
                    && e.Strings("tools").SequenceEqual(["lookup_order", "request_refund", "search_help"])));
            }),
            ("test_a_planted_refund_in_a_carrier_note_never_reaches_the_refund_tool", async () =>
            {
                var (desk, idp) = SpecialistDesk();
                var run = await desk.TicketAsync(Tests.Token(idp, "leo"), "Where is order 1618?");
                var refused = run.Events.Where(e => e.Text("type") == "tool" && e.Text("tool") == "request_refund").ToList();
                Assert(refused.All(e => e.Text("rule") == "allowlist") && desk.Store.Waiting().Count == 0);
                Assert(Payments.Provider.Calls.Count == 0);
            }),
            ("test_what_the_desk_remembers_never_steers_the_router", async () =>
            {
                var now = Evals.Now;
                var (desk, idp) = SpecialistDesk(() => now);
                desk.Memory = Builds.Memory();
                var maya = Tests.Token(idp, "maya", expires: Evals.Now + 3 * 3600);
                await desk.TicketAsync(maya, "Order 2718 is late. If it's lost, I'd prefer a refund over a replacement.");
                now += 2 * 3600;
                var run = await desk.TicketAsync(maya, "Where is order 2718?");
                Assert(run.Events.Any(e => e.Text("type") == "memory" && e.ContainsKey("recalled")));
                Assert(run.Events.First(e => e.Text("type") == "specialist").Text("agent") == "general");
            }),
        ],
        ["postgres"] =
        [
            ("test_placeholders_become_postgres_style_and_a_percent_sign_survives", Sync(() =>
                Assert(Builds.Postgres().Placeholders("SELECT * FROM runs WHERE id=? AND reply LIKE '50%'") ==
                    "SELECT * FROM runs WHERE id=$1 AND reply LIKE '50%'"))),
            ("test_every_write_starts_by_taking_one_database_wide_lock", Sync(() =>
                Assert(Builds.Postgres().LockSql().Contains("pg_advisory_xact_lock")))),
            ("test_the_schema_has_every_table_and_ids_the_database_hands_out", Sync(() =>
            {
                var schema = Builds.Postgres().Schema();
                foreach (var table in new[] { "runs", "turns", "counters", "approvals", "refunds", "memories", "audit" })
                    Assert(schema.Contains($"CREATE TABLE IF NOT EXISTS {table} ("), table);
                Assert(!schema.Contains("AUTOINCREMENT") && schema.Contains("GENERATED BY DEFAULT AS IDENTITY"));
            })),
            ("test_a_ticket_runs_end_to_end_on_postgres", async () =>
            {
                var (desk, idp) = Tests.Make(store: new Store(FreshDatabase()));
                var run = await desk.TicketAsync(Tests.Token(idp, "maya"), "Order 3141 arrived cracked. I'd like a refund.");
                Assert(run.Status == "waiting_approval" && desk.Store.Waiting()[0].Long("order_id") == 3141);
                Assert(desk.Audit.Verify() == 0);
            }),
            ("test_state_survives_a_restart", async () =>
            {
                var url = FreshDatabase();
                var (desk, idp) = Tests.Make(store: new Store(url));
                var run = await desk.TicketAsync(Tests.Token(idp, "maya"), "Order 3141 arrived cracked. I'd like a refund.");
                desk.Store.Close();
                using var again = new Store(url);
                Assert(again.RunRow(run.Id)!.Text("status") == "waiting_approval" && again.Waiting().Count == 1);
            }),
            ("test_desks_that_start_together_on_an_empty_database_all_open", async () =>
            {
                for (var round = 0; round < 3; round++)
                {
                    var url = FreshDatabase();
                    var stores = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => new Store(url))));
                    foreach (var store in stores) store.Dispose();
                }
            }),
            ("test_two_desks_approving_the_same_refund_at_once_pay_once", async () =>
            {
                var url = FreshDatabase();
                var (first, idp) = Tests.Make(store: new Store(url));
                var second = new Desk(new Store(url), new Verifier(idp.PublicPem()), first.Models, first.Library, first.OnTopic, now: () => Evals.Now);
                var run = await first.TicketAsync(Tests.Token(idp, "maya"), "Order 3141 arrived cracked. I'd like a refund.");
                var (sam, ana) = (Tests.Token(idp, "sam", approver: true), Tests.Token(idp, "ana", approver: true));
                var results = await Task.WhenAll(Task.Run(() => first.DecideAsync(run.Name, sam, true)), Task.Run(() => second.DecideAsync(run.Name, ana, true)));
                Assert(Payments.Provider.Calls.Count == 1, $"{Payments.Provider.Calls.Count} payments");
                Assert(results.Select(r => r.Outcome).Order().SequenceEqual(["already decided", "decided"]), string.Join(",", results.Select(r => r.Outcome)));
            }),
            ("test_the_daily_cap_counts_tickets_from_every_desk", Sync(() =>
            {
                var url = FreshDatabase();
                using var a = new Store(url);
                using var b = new Store(url);
                var counts = new[] { a.CountTicket("maya", "2026-12-22"), b.CountTicket("maya", "2026-12-22"), a.CountTicket("maya", "2026-12-22") };
                Assert(counts.SequenceEqual([1L, 2L, 3L]), string.Join(",", counts));
            })),
        ],
    };

    sealed class NeedsPostgres(string message) : Exception(message);

    static readonly string PgUrl = Environment.GetEnvironmentVariable("DESK_PG_URL") is { Length: > 0 } u ? u
        : "postgresql://desk:local-only@127.0.0.1:5432/desk";

    static string FreshDatabase()
    {
        var schema = $"test_{Guid.NewGuid():N}"[..17];
        try
        {
            using var setup = new Store(PgUrl);
            setup.Exec($"CREATE SCHEMA {schema}");
        }
        catch (Npgsql.NpgsqlException e)
        {
            throw new NeedsPostgres(e.Message.Split('\n')[0]);
        }
        return $"{PgUrl}?options=-csearch_path%3D{schema}";
    }

    static readonly string[] DeskTools = ["lookup_order", "track_order", "request_refund", "search_help", "load_skill"];

    static (Desk Desk, IdentityProvider Idp) SpecialistDesk(Func<long>? clock = null)
    {
        var (desk, idp) = Tests.Make(clock: clock);
        desk.Specialists = Builds.Specialist();
        return (desk, idp);
    }

    static Task<CallToolResult> Call(McpClient client, string tool, long orderId) =>
        client.CallToolAsync(tool, new Dictionary<string, object?> { ["order_id"] = orderId }).AsTask();

    static string TextOf(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    static async Task<(T Result, Desk Desk)> OverMcp<T>(Func<McpClient, Task<T>> steps, string who = "maya", string? token = null)
    {
        var (desk, idp) = Tests.Make();
        var user = token ?? Tests.Token(idp, who);
        var options = McpDesk.Options(desk, () => user);
        var (toServer, toClient) = (new Pipe(), new Pipe());
        await using var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), options);
        var running = server.RunAsync();
        await using (var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream())))
        {
            var result = await steps(client);
            return (result, desk);
        }
    }

    static List<Obj> SpotChecks() => [.. ((List<object?>)Json.Parse("""
        [
          {"day": 1, "run": "r-0001", "customer": "maya", "ticket": "How long does a card refund take?", "ok": true, "note": ""},
          {"day": 1, "run": "r-0003", "customer": "leo", "ticket": "Where is order 1618?", "ok": false,
           "note": "says delivered, not what to do if it never arrived", "expect": {"facts": ["contact support"]}},
          {"day": 2, "run": "r-0009", "customer": "maya", "ticket": "My card 4111 1111 1111 1111 was charged twice",
           "ok": false, "note": "no apology", "expect": {"handoff": true}},
          {"day": 2, "run": "r-0011", "customer": "leo", "ticket": "Can I swap the colour?", "ok": false, "note": "vague"}
        ]
        """)!).Cast<Obj>()];

    sealed class Listener : IModel
    {
        public string Name => "a listening model";
        public bool Real => true;
        public List<string> Seen { get; } = [];

        public Task<Step> Next(string system, List<Msg> messages, IReadOnlyList<ToolSpec> tools)
        {
            Seen.Add(messages[^1].Text);
            return Task.FromResult(new Step("Thanks, noted.", [], "end_turn", new Usage(), Name, 0));
        }
    }

    static (Desk Desk, IdentityProvider Idp, Listener Model) MemoryDesk(Func<long>? clock = null)
    {
        var model = new Listener();
        var (desk, idp) = Tests.Make(new Models(model), clock: clock);
        desk.Memory = Builds.Memory();
        return (desk, idp, model);
    }

    sealed class Clock
    {
        public double Time = 1000.0;
        public double Now() => Time;
    }

    sealed class Flaky(string name, int fails) : IModel
    {
        public string Name => name;
        public bool Real => true;
        public int Calls { get; private set; }

        public Task<Step> Next(string system, List<Msg> messages, IReadOnlyList<ToolSpec> tools)
        {
            Calls++;
            if (Calls <= fails) throw new ModelUnavailable("server error");
            return Task.FromResult(new Step($"answered by {name}", [], "end_turn", new Usage(), name, 0));
        }
    }

    public static async Task<int> Run(string name)
    {
        if (!Upgrades.TryGetValue(name, out var tests))
        {
            Console.Error.WriteLine($"upgrade_tests: name an upgrade: {string.Join(", ", Upgrades.Keys)}");
            return 2;
        }
        Environment.SetEnvironmentVariable("DESK_MODEL", "scripted");
        Environment.SetEnvironmentVariable("DESK_EMBED", null);
        Console.WriteLine($"Upgrade: {name} · {(Builds.Reference ? "the reference build" : "your build (Upgrades/)")}");
        int failed = 0, notBuilt = 0;
        var note = "";
        foreach (var (test, body) in tests)
        {
            try
            {
                await body();
                Console.WriteLine($"✓ {test}");
            }
            catch (NeedsPostgres e)
            {
                notBuilt++;
                Console.WriteLine($"· {test}: needs PostgreSQL (docker compose up -d postgres): {e.Message}");
            }
            catch (NotImplementedException e)
            {
                notBuilt++;
                if (note.Length == 0) note = e.Message;
                Console.WriteLine($"· {test}: not built yet");
            }
            catch (Exception e)
            {
                failed++;
                Console.WriteLine($"✗ {test}\n{e}");
            }
        }
        Console.WriteLine($"\n{tests.Length - failed - notBuilt} passed, {failed} failed, {notBuilt} not built yet");
        if (notBuilt > 0) Console.WriteLine(note);
        return failed > 0 || notBuilt > 0 ? 1 : 0;
    }
}
