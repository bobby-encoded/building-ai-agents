
using System.Text.Json.Nodes;

namespace AutonomyLevels;

public static class AutonomyTests
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    public static int RunAll()
    {
        (string, Func<Task>)[] tests =
        [
            ("test_a_person_saying_no_stops_the_refund_at_every_level", () =>
            {
                var args = new JsonObject { ["order_id"] = 3141, ["amount"] = 64.5 };
                foreach (var (level, limit) in new[] { ("approve", 0.0), ("act", 10.0) })
                    Check(!Autonomy.Guard(level, limit, (_, _) => false, [])("issue_refund", args), level);
                return Task.CompletedTask;
            }),
            ("test_act_acts_alone_only_under_the_limit", async () =>
            {
                var r = await Autonomy.RunTicket("act", 100.0);
                Check(r.Who == "the agent, on its own" && r.Money == "REFUND order=3141 amount=64.50", r.Who);
                Check((await Autonomy.RunTicket("act", 50.0)).Who == "a person said yes", "over the limit");
            }),
            ("test_approve_always_asks_a_person", async () =>
            {
                var r = await Autonomy.RunTicket("approve", 1000.0);
                Check(r.Who == "a person said yes" && r.Money == "REFUND order=3141 amount=64.50", r.Who);
            }),
            ("test_suggest_drafts_and_moves_no_money", async () =>
            {
                var r = await Autonomy.RunTicket("suggest", 0.0);
                Check(r.Who == "drafted for a person" && r.Money == "no refund" && r.Reply.Contains("person"), r.Who);
            }),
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
