
using System.Diagnostics;
using AgentLoop;

namespace Monitoring;

public static class MonitoringTests
{
    const string Refund = "Order 3141 arrived cracked, can I get a refund?";

    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    static async Task<(Ticket Done, List<Activity> Spans)> Traced(string ask, string customer = "maya", IReadOnlyList<AgentTool>? tools = null, string version = "v2")
    {
        using var collect = new Collect();
        var done = await Desk.RunTicket(new AgentVersion(version), ask, customer, version, tools);
        return (done, collect.Spans.ToList());
    }

    static async Task OneTracePerTicketWithASpanPerStep()
    {
        var (done, spans) = await Traced(Refund);
        var names = spans.Select(s => s.DisplayName).ToList();
        Check(names.SequenceEqual(["invoke_agent desk", "chat scripted-stand-in-v2", "execute_tool lookup_order",
            "chat scripted-stand-in-v2", "execute_tool get_refund_policy", "chat scripted-stand-in-v2",
            "execute_tool issue_refund", "chat scripted-stand-in-v2"]), string.Join(",", names));
        var root = spans[0];
        Check(spans.All(s => s.TraceId == root.TraceId), "one trace");
        Check(spans.Skip(1).All(s => s.ParentSpanId == root.SpanId), "every step hangs off the root");
        Check((string?)root.GetTagItem("app.customer") == "maya" && (bool?)root.GetTagItem("app.handed_to_person") == false, "root tags");
        Check((string?)spans[6].GetTagItem("gen_ai.tool.call.arguments") == "{\"order_id\":3141,\"amount\":64.5}", "arguments");
        Check(spans.Where(s => s.DisplayName.StartsWith("chat")).Sum(s => (int)s.GetTagItem("gen_ai.usage.input_tokens")!) == done.Usage.Prompt, "tokens");
        Check(done.Calls == 4 && done.Tools == 3 && done.Refunds.SequenceEqual(["order=3141 amount=64.50"]), "ticket");
    }

    static async Task TheTicketTextIsNotRecorded()
    {
        var (_, spans) = await Traced("Where is order 2718? My phone is 555-0100.");
        Check(!spans.Any(s => s.TagObjects.Any(t => $"{t.Value}".Contains("555-0100"))), "ticket text leaked");
    }

    static async Task ABlockedToolCallIsAnErrorSpan()
    {
        var broken = Shop.Tools.Select(t => t.Name == "lookup_order" ? t with { Run = _ => throw new TimeoutException() } : t).ToList();
        var (_, spans) = await Traced("Where is order 2718?", tools: broken);
        var tool = spans.First(s => s.DisplayName == "execute_tool lookup_order");
        Check((string?)tool.GetTagItem("error.type") == "tool_error" && tool.Status == ActivityStatusCode.Error, "error span");
    }

    static async Task TheTraceShowsTheCachedLookupBug()
    {
        var tools = Desk.WithCachedLookup(Shop.Tools);
        await Traced(Refund, "maya", tools);
        var (_, spans) = await Traced("Where is order 2718?", "leo", tools);
        var lookup = spans.First(s => s.DisplayName == "execute_tool lookup_order");
        Check((string?)lookup.GetTagItem("gen_ai.tool.call.arguments") == "{\"order_id\":2718}", "asked for 2718");
        Check(((string)lookup.GetTagItem("gen_ai.tool.call.result")!).StartsWith("Order 3141"), "got 3141");
        Check(Traces.Tree(spans).Any(l => l.Contains("Order 3141")), "tree shows it");
    }

    static async Task TheKillSwitchHandsEveryTicketToAPersonWithoutCallingTheModel()
    {
        Environment.SetEnvironmentVariable(Desk.KillSwitch, "1");
        (Ticket Done, List<Activity> Spans) r;
        try { r = await Traced(Refund); }
        finally { Environment.SetEnvironmentVariable(Desk.KillSwitch, null); }
        Check(r.Done.Answer == Desk.Killed && r.Done.HandedOver && r.Done.Calls == 0 && r.Done.Refunds.Count == 0, "killed");
        Check(r.Spans.Count == 1 && (bool?)r.Spans[0].GetTagItem("app.kill_switch") == true, "one root span");
    }

    static async Task ReportNumbersAndAlerts()
    {
        Check(Report.P95([.. Enumerable.Repeat(1.0, 19), 9.0]) == 1.0 && Report.P95([.. Enumerable.Repeat(1.0, 18), 9.0, 9.0]) == 9.0
              && Report.P95([3.0]) == 3.0, "p95");
        Check(Report.Percent(1, 8) == 13 && Report.Percent(0, 5) == 0 && Report.Percent(3, 0) == 0, "percent");
        var tickets = new List<Ticket>();
        for (var n = 0; n < 4; n++) tickets.Add(await Desk.RunTicket(new AgentVersion("v1"), "Where is my order?", $"c{n}", "v1"));
        tickets.Add(await Desk.RunTicket(new AgentVersion("v1"), Refund, "c9", "v1"));
        var lines = Report.Lines(tickets, [.. Enumerable.Repeat(true, 17), .. Enumerable.Repeat(false, 3)]);
        Check(lines[3].Contains("4 of 5, 80%") && lines[3].EndsWith("ALERT"), lines[3]);
        Check(lines[4].Contains("1, $64.50"), lines[4]);
        Check(lines[5].EndsWith("ALERT"), "85% of 20 is under 90%");
        Check(Report.Lines(tickets, [.. Enumerable.Repeat(true, 19), false])[5].EndsWith("ok"), "95% isn't");
        Check(Report.Lines(tickets, [true, false])[5].EndsWith("too few to judge"), "too few");
    }

    static async Task VersionsDifferInOneBehaviourEach()
    {
        Check((await Release.Ticket("v1", "Where is my order?")).HandedOver, "v1 hands over");
        Check((await Release.Ticket("v2", "Where is my order?")).Answer.Contains("order number"), "v2 asks");
        var (v2, v3) = (await Release.Ticket("v2", "Where is order 2718?"), await Release.Ticket("v3", "Where is order 2718?"));
        Check(v2.Answer == v3.Answer && v2.Calls == 2 && v3.Calls == 3, "v3 looks up twice");
    }

    static async Task GateRunsTheGoldenCases()
    {
        Check((await Release.Gate("v1")).SequenceEqual(["no number"]), "v1 fails one");
        Check((await Release.Gate("v2")).Count == 0 && (await Release.Gate("v3")).Count == 0, "v2 and v3 pass");
    }

    static async Task ShadowDropsTheCandidatesRefunds()
    {
        var (differ, total, dropped) = await Release.Shadow("v1", "v2");
        Check(differ == 1 && total == 5 && dropped.SequenceEqual(["order=3141 amount=64.50"]), $"{differ} {total} {string.Join(",", dropped)}");
        var args = new System.Text.Json.Nodes.JsonObject { ["order_id"] = 3141, ["amount"] = 64.5 };
        Check(Desk.DryRun(Shop.Tools, [])[2].Run(args).StartsWith("Refund of $64.50"), "dry run answers the same");
    }

    static Task TheCanarySplitIsStableAndAboutTheRightSize()
    {
        Check(Release.Fnv1a("a") == 0xE40C292C && Release.Fnv1a("foobar") == 0xBF9CF968, "the published FNV-1a vectors");
        var share = Enumerable.Range(0, 1000).Count(n => Release.Fnv1a($"x{n}") % 100 < Release.CanaryPercent);
        Check(share is > 150 and < 250, share.ToString());
        return Task.CompletedTask;
    }

    static async Task CanaryPromotesV2AndRollsBackV3()
    {
        var (b, test, why) = await Release.Canary("v1", "v2");
        Check(why == "" && b.Handed == 6 && test.Handed == 0, "promote v2");
        (b, test, why) = await Release.Canary("v2", "v3");
        Check(why == "calls per ticket up 23% (budget +10%)" && b.PerTicket() == "2.3" && test.PerTicket() == "2.8", why);
    }

    static async Task AbNeedsEnoughTicketsAndAGapPastTheNoise()
    {
        Check((await Release.Ab("v1", "v2"))[^1] == "  → v2 is better", "winner");
        Check((await Release.Ab("v2", "v3"))[^1] == "  → no winner: the difference is inside the noise", "noise");
        Check((await Release.Ab("v1", "v2", customers: 40))[^1].StartsWith("  → too few tickets to call"), "too few");
    }

    public static int RunAll()
    {
        (string, Func<Task>)[] tests =
        [
            ("test_a_blocked_tool_call_is_an_error_span", ABlockedToolCallIsAnErrorSpan),
            ("test_ab_needs_enough_tickets_and_a_gap_past_the_noise", AbNeedsEnoughTicketsAndAGapPastTheNoise),
            ("test_canary_promotes_v2_and_rolls_back_v3", CanaryPromotesV2AndRollsBackV3),
            ("test_gate_runs_the_golden_cases", GateRunsTheGoldenCases),
            ("test_one_trace_per_ticket_with_a_span_per_step", OneTracePerTicketWithASpanPerStep),
            ("test_report_numbers_and_alerts", ReportNumbersAndAlerts),
            ("test_shadow_drops_the_candidates_refunds", ShadowDropsTheCandidatesRefunds),
            ("test_the_canary_split_is_stable_and_about_the_right_size", TheCanarySplitIsStableAndAboutTheRightSize),
            ("test_the_kill_switch_hands_every_ticket_to_a_person_without_calling_the_model", TheKillSwitchHandsEveryTicketToAPersonWithoutCallingTheModel),
            ("test_the_ticket_text_is_not_recorded", TheTicketTextIsNotRecorded),
            ("test_the_trace_shows_the_cached_lookup_bug", TheTraceShowsTheCachedLookupBug),
            ("test_versions_differ_in_one_behaviour_each", VersionsDifferInOneBehaviourEach),
        ];
        foreach (var (name, run) in tests)
        {
            run().GetAwaiter().GetResult();
            Console.WriteLine($"✓ {name}");
        }
        Console.WriteLine($"{tests.Length} passed");
        return 0;
    }
}
