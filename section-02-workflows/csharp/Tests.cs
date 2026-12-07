
namespace WorkflowPatterns;

public static class Tests
{
    private static void Quiet(string label, string text) { }

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception($"failed: {what}");
    }

    private sealed class Fixed(string reply) : ILlm
    {
        public List<Call> Calls { get; } = [];
        public Task<string> Ask(string system, string user, Tier tier = Tier.Smart)
        {
            lock (Calls) Calls.Add(new Call(tier, system, user, reply));
            return Task.FromResult(reply);
        }
    }

    private sealed class Slow : ILlm
    {
        private readonly OfflineLlm inner = new();
        private int inFlight;
        public int Peak;
        public List<Call> Calls => inner.Calls;
        public async Task<string> Ask(string system, string user, Tier tier = Tier.Smart)
        {
            var now = Interlocked.Increment(ref inFlight);
            lock (this) Peak = Math.Max(Peak, now);
            await Task.Delay(30);
            try { return await inner.Ask(system, user, tier); }
            finally { Interlocked.Decrement(ref inFlight); }
        }
    }

    private static async Task ChainGateStopsBeforeTheSecondCall()
    {
        var llm = new OfflineLlm();
        var answer = await Patterns.Chain(llm, Desk.NoOrder, Quiet);
        Check(llm.Calls.Count == 1, "the draft step never ran");
        Check(answer.Contains("order number"), answer);
    }

    private static Task FactsInACodeFenceStillParse()
    {
        Check(Patterns.GateFacts(Patterns.Unfence("```json\n{\"order_id\": 2718, \"issue\": \"late\"}\n```")) is null, "fenced");
        Check(Patterns.GateFacts(Patterns.Unfence("```json\n{\"order_id\": null, \"issue\": \"damaged\"}\n```")) == "no order number in the message", "fenced, no order");
        return Task.CompletedTask;
    }

    private static Task ReplyGateRules()
    {
        Check(Patterns.GateReply("Order 3141 is on its way.", 3141) is null, "ok");
        Check(Patterns.GateReply("It's on its way.", 3141) == "doesn't mention the order number", "order");
        Check(Patterns.GateReply("Order 3141: we guarantee Friday.", 3141) == "makes a guarantee", "guarantee");
        Check(Patterns.GateReply("Order 3141 " + string.Concat(Enumerable.Repeat("word ", 80)), 3141)!.StartsWith("too long"), "long");
        return Task.CompletedTask;
    }

    private static async Task RouteSendsGeneralQuestionsToTheFastModel()
    {
        var llm = new OfflineLlm();
        await Patterns.Route(llm, Desk.Tickets[2], Quiet);
        Check(llm.Calls.Select(c => c.Tier).SequenceEqual([Tier.Fast, Tier.Fast]), "both calls fast");
    }

    private static async Task RouteFallsBackOnAnUnknownLabel()
    {
        var llm = new Fixed("billing?!");
        await Patterns.Route(llm, "hello", Quiet);
        Check(llm.Calls[1].System == Patterns.Handlers["general"].System, "general desk");
    }

    private static async Task SectioningReallyRunsInParallel()
    {
        var llm = new Slow();
        await Patterns.Sectioning(llm, Desk.CardInTicket, Quiet);
        Check(llm.Peak == 2, $"peak {llm.Peak}");
    }

    private static async Task SectioningHoldsSensitiveMessages()
    {
        var final = await Patterns.Sectioning(new OfflineLlm(), Desk.CardInTicket, Quiet);
        Check(final.StartsWith("Held for a person"), final);
    }

    private static async Task VoteMajority()
    {
        Check(await Patterns.Vote(new OfflineLlm(), Desk.Outage, Quiet), "outage is urgent");
        Check(!await Patterns.Vote(new OfflineLlm(), Desk.Tickets[2], Quiet), "shipping question is not");
    }

    private static Task PlanIsCheckedLikeAnyInput()
    {
        Check(Patterns.ParsePlan("```json\n[\"a\", \"b\"]\n```").SequenceEqual(["a", "b"]), "fences");
        Check(Patterns.ParsePlan("[\"1\",\"2\",\"3\",\"4\",\"5\",\"6\",\"7\"]").Count == 5, "cap");
        foreach (var bad in new[] { "{\"a\": 1}", "[1, 2]" })
        {
            try { Patterns.ParsePlan(bad); }
            catch (ArgumentException) { continue; }
            throw new Exception($"accepted {bad}");
        }
        return Task.CompletedTask;
    }

    private static async Task EvaluatorPassesInThreeRounds()
    {
        var llm = new OfflineLlm();
        var (draft, passed) = await Patterns.EvaluateOptimize(llm, Desk.RefundComplaint, Quiet);
        Check(passed && draft.Contains("5-7 business days"), draft);
        Check(llm.Calls.Count == 6, $"{llm.Calls.Count} calls");
        Check(draft.Contains("approves") && !draft.Contains("refunded"), draft);
    }

    private static async Task JudgeFailsAReplyThatClaimsARefund()
    {
        var llm = new OfflineLlm();
        var claimed = "Sorry it arrived broken. We've refunded the full $64.50. It reaches your card in 5-7 business days.";
        var verdict = await llm.Ask(Patterns.Judge, claimed, Tier.Fast);
        Check(verdict.StartsWith("FAIL") && verdict.Contains("already happened"), verdict);
        var promised = "Sorry it arrived broken. Once a person approves it, we'll refund $64.50 in 5-7 business days.";
        Check(await llm.Ask(Patterns.Judge, promised, Tier.Fast) == "PASS", "promise passes");
    }

    private static async Task EvaluatorStopsAtTheCap()
    {
        var llm = new Fixed("FAIL: never good enough");
        var (_, passed) = await Patterns.EvaluateOptimize(llm, "x", Quiet, maxRounds: 2);
        Check(!passed && llm.Calls.Count == 4, "stopped after 2 rounds");
    }

    public static async Task<int> RunAll()
    {
        (string Name, Func<Task> Run)[] tests =
        [
            ("test_chain_gate_stops_before_the_second_call", ChainGateStopsBeforeTheSecondCall),
            ("test_evaluator_passes_in_three_rounds", EvaluatorPassesInThreeRounds),
            ("test_evaluator_stops_at_the_cap", EvaluatorStopsAtTheCap),
            ("test_facts_in_a_code_fence_still_parse", FactsInACodeFenceStillParse),
            ("test_judge_fails_a_reply_that_claims_a_refund", JudgeFailsAReplyThatClaimsARefund),
            ("test_plan_is_checked_like_any_input", PlanIsCheckedLikeAnyInput),
            ("test_reply_gate_rules", ReplyGateRules),
            ("test_route_falls_back_on_an_unknown_label", RouteFallsBackOnAnUnknownLabel),
            ("test_route_sends_general_questions_to_the_fast_model", RouteSendsGeneralQuestionsToTheFastModel),
            ("test_sectioning_holds_sensitive_messages", SectioningHoldsSensitiveMessages),
            ("test_sectioning_really_runs_in_parallel", SectioningReallyRunsInParallel),
            ("test_vote_majority", VoteMajority),
        ];
        foreach (var (name, run) in tests)
        {
            await run();
            Console.WriteLine($"✓ {name}");
        }
        Console.WriteLine($"{tests.Length} passed");
        return 0;
    }
}
