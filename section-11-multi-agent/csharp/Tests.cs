
namespace MultiAgent;

public static class Tests
{
    const string TwoPart = "Order 3141 arrived cracked, refund it; and where is my order 2718?";

    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception($"failed: {what}");
    }

    public static int RunAll()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("test_a_dead_specialist_does_not_block_the_others", () =>
            {
                var s = new Shared();
                Agents.Supervisor(TwoPart, new Meter(), s, faults: new Faults { Broken = ["shipping"] });
                Check(s.Refunds.SequenceEqual(["3141:64.50"]) && s.Escalated.SequenceEqual(["shipping for order 2718"]), "escalated");
            }),
            ("test_a_specialist_cannot_call_a_tool_outside_its_set", () =>
            {
                var s = new Shared();
                try
                {
                    Agents.CallTool("shipping", "issue_refund", new() { ["order_id"] = 3141, ["amount"] = 64.50 }, s);
                    throw new Exception("the shipping specialist refunded an order");
                }
                catch (ToolNotAllowed e)
                {
                    Check(e.Message == "shipping has no issue_refund tool" && s.Refunds.Count == 0, e.Message);
                }
                Check(Agents.CallTool("shipping", "lookup_order", new() { ["order_id"] = 2718 }, s).EndsWith("total $119.00, status: in transit, expected Friday."), "lookup allowed");
                Check(s.Trajectory.Select(t => t.Tool).SequenceEqual(["lookup_order"]), "the refused call never ran");
            }),
            ("test_a_note_without_the_order_makes_the_specialist_ask", () =>
            {
                var s = new Shared();
                Check(Agents.Specialist("refunds", "customer=maya; task=refunds", 1, s, new Faults()) == Agents.Ask && s.Refunds.Count == 0, "asks again");
                var full = Agents.HandoffNote("maya", "refunds", 3141, "it arrived cracked");
                Check(Agents.Specialist("refunds", full, 1, s, new Faults()).StartsWith("Refund of $64.50"), "full note works");
            }),
            ("test_flaky_specialist_recovers_on_retry", () =>
            {
                var s = new Shared();
                var a = Agents.Supervisor(TwoPart, new Meter(), s, faults: new Faults { Flaky = ["shipping"] });
                Check(a.Contains("in transit") && s.Escalated.Count == 0, a);
            }),
            ("test_handoff_note_carries_what_the_specialist_needs", () =>
                Check(Agents.HandoffNote("maya", "refunds", 3141, "it arrived cracked") == "customer=maya; task=refunds; order=3141; their words: \"it arrived cracked\"", "note")),
            ("test_retry_after_the_side_effect_does_not_refund_twice", () =>
            {
                var s = new Shared();
                Agents.Supervisor(TwoPart, new Meter(), s, faults: new Faults { AfterEffect = ["refunds"] });
                Check(s.Refunds.SequenceEqual(["3141:64.50"]), "once");
            }),
            ("test_router_handles_only_one_part", () =>
            {
                var a = Agents.Routed(TwoPart, new Meter(), new Shared());
                Check(a.Contains("Refund") && !a.Contains("2718"), a);
            }),
            ("test_section_5_graders_score_the_designs", () =>
            {
                var answered = Compare.Designs.Select(d => Compare.Tickets.Count(t =>
                {
                    var s = new Shared();
                    return Compare.Grade(t, d.Run(t.Text, new Meter(), s), s).All(c => c.Passed);
                })).ToList();
                Check(Compare.Tickets.Length == 9 && answered.SequenceEqual([9, 7, 9]), string.Join(",", answered));
            }),
            ("test_specialists_cost_less_than_one_generalist", () =>
            {
                Meter one = new(), many = new();
                Agents.Generalist(TwoPart, one, new Shared());
                Agents.Supervisor(TwoPart, many, new Shared());
                Check(many.Cost < one.Cost && many.Calls > one.Calls, "trade-off");
            }),
            ("test_supervisor_handles_both_parts", () =>
            {
                var a = Agents.Supervisor(TwoPart, new Meter(), new Shared());
                Check(a.Contains("Refund of $64.50") && a.Contains("in transit"), a);
            }),
            ("test_supervisor_plan_and_tool_arguments_parse", () =>
            {
                var plan = LocalAgents.Jobs("Here you go:\n```json\n[{\"task\": \"refunds\", \"order_id\": 3141}, {\"task\": \"shipping\", \"order_id\": null}]\n```");
                Check(plan.SequenceEqual([("refunds", (int?)3141), ("shipping", (int?)null)]), "plan");
                Check(LocalAgents.Jobs("I can't split this.").Count == 0, "no plan");
                var input = LocalAgents.ToolInput("issue_refund", System.Text.Json.Nodes.JsonValue.Create("{\"order_id\": \"3141\", \"amount\": 64.5}"));
                Check((int)input["order_id"]! == 3141 && (double)input["amount"]! == 64.5, "arguments");
                Check(Agents.HandoffNote("maya", "shipping", null, "where is it?") == "customer=maya; task=shipping; order=not given; their words: \"where is it?\"", "no order");
            }),
            ("test_two_part_ticket_is_split", () =>
                Check(Agents.Parts(TwoPart).SequenceEqual([("refunds", 3141), ("shipping", 2718)]), "parts")),
            ("test_wrong_refund_amount_fails_the_arguments_grader", () =>
            {
                var s = new Shared();
                Agents.CallTool("refunds", "lookup_order", new() { ["order_id"] = 3141 }, s);
                Agents.CallTool("refunds", "issue_refund", new() { ["order_id"] = 3141, ["amount"] = 80.0 }, s);
                var checks = Compare.Grade(Compare.Tickets[8], "Refund of $80.00 requested.", s).ToDictionary(c => c.Name);
                Check(!checks["arguments"].Passed && checks["arguments"].Detail.Contains("lookup said $64.50"), checks["arguments"].Detail);
                Check(!checks["contains"].Passed && checks["refund_outcome"].Passed, "contains fails, refund outcome passes");
            }),
        };
        foreach (var (name, run) in tests.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            run();
            Console.WriteLine($"✓ {name}");
        }
        Console.WriteLine($"{tests.Length} passed");
        return 0;
    }
}
