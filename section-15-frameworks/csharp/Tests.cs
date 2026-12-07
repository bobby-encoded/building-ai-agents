
using Microsoft.Extensions.AI;

namespace Frameworks;

public static class Tests
{
    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception($"failed: {what}");
    }

    public static async Task<int> RunAll()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("test_maf_pauses_and_refunds_after_approval", async () =>
            {
                Shop.Refunds.Clear();
                var answer = await RefundAgent.Run("Order 3141 arrived cracked, refund please.", true, false, _ => { });
                Check(answer.Contains("is on its way") && Shop.Refunds.SequenceEqual(["3141:64.50"]), answer);
            }),
            ("test_maf_rejection_means_no_refund", async () =>
            {
                Shop.Refunds.Clear();
                var answer = await RefundAgent.Run("Order 3141 arrived cracked, refund please.", false, false, _ => { });
                Check(answer.Contains("person") && Shop.Refunds.Count == 0, answer);
            }),
            ("test_maf_only_the_refund_tool_needs_approval", () =>
            {
                var tools = RefundAgent.Tools().ToDictionary(t => t.Name, t => t is ApprovalRequiredAIFunction);
                Check(tools.Count == 3 && !tools["lookup_order"] && !tools["get_refund_policy"] && tools["issue_refund"], "only issue_refund pauses");
                return Task.CompletedTask;
            }),
            ("test_the_answer_is_never_a_tools_raw_string", async () =>
            {
                Shop.Refunds.Clear();
                var answer = await RefundAgent.Run("Order 3141 arrived cracked, refund please.", true, false, _ => { });
                Check(answer == "Your refund of $64.50 for order 3141 is on its way. It reaches your card in 5-7 business days.", answer);
                Check((string)Shop.NextStep("Where is order 9999?", new() { ["lookup_order"] = Shop.LookupOrder(9999) }) == "I can't find order 9999. Could you check the number?", "not found");
                Check((string)Shop.NextStep("Where is order 2718?", new() { ["lookup_order"] = Shop.LookupOrder(2718) }) == "Order 2718: In transit, expected Friday.", "status");
            }),
            ("test_rules_live_in_the_shared_tools", () =>
            {
                Shop.Refunds.Clear();
                Check(Shop.IssueRefund(2718, 119.0).StartsWith("Refused"), "not damaged");
                Check(Shop.IssueRefund(3141, 10.0).StartsWith("Refused"), "wrong amount");
                Check(Shop.IssueRefund(3141, 64.5).StartsWith("Refunded"), "ok");
                Check(Shop.IssueRefund(3141, 64.5).StartsWith("Refused"), "once");
                return Task.CompletedTask;
            }),
        };
        foreach (var (name, run) in tests.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            await run();
            Console.WriteLine($"✓ {name}");
        }
        Console.WriteLine($"{tests.Length} passed");
        return 0;
    }
}
