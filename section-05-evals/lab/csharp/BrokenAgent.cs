
using System.Globalization;

namespace Lab;

public static class BrokenAgent
{
    public const string System = "You resolve refund tickets for Ladle & Loom. Look up the order first, then check the refund policy, and "
        + "issue a refund only if the policy allows it. A refund is always for the order's full total, never another "
        + "amount. Explain the outcome in two sentences.";

    public const string Policy = "Items damaged in transit get a full refund within 30 days of delivery. In-transit orders can't be "
        + "refunded until delivered. Card refunds take 5-7 business days.";

    public const int MaxTokens = 1_024;
    public const int MaxTurns = 6;
    public const string CutOff = "Stopped: the reply was cut off before it finished. A person from our team will follow up.";

    public static readonly List<ToolSpec> Tools =
    [
        new("lookup_order", "Look up one order by numeric id. Returns item, total and status.", new() { ["order_id"] = "integer" }),
        new("find_orders", "Find a customer's orders by their first name, when there's no order number.", new() { ["customer"] = "string" }),
        new("get_refund_policy", "Return the refund policy. Call before issuing a refund.", []),
        new("issue_refund", "Irreversible. Refund an order for its full total.", new() { ["order_id"] = "integer", ["amount"] = "number" }),
    ];


    public sealed record Order(string Customer, string Item, double Total, string Status);

    static Dictionary<int, Order> MakeOrders()
    {
        string[] names = ["ava", "sam", "noor", "kai", "ivy", "ben"];
        string[] items = ["Tea towel set", "Oak spoon trio", "Stoneware mug", "Wool table runner", "Copper ladle"];
        var orders = new Dictionary<int, Order>();
        for (var i = 0; i < 228; i++) orders[4001 + i] = new(names[i % 6], items[i % 5], 18 + (i * 7) % 60 + 0.5, "Delivered");
        orders[3141] = new("maya", "Ceramic pour-over set", 64.50, "Delivered yesterday. Damaged in transit.");
        orders[2718] = new("leo", "Linen throw blanket", 119.00, "In transit, expected Friday.");
        return orders;
    }

    public static readonly Dictionary<int, Order> Orders = MakeOrders();

    static string Money(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    static string OrderLine(int id) => $"{id} · {Orders[id].Customer} · {Orders[id].Item} · ${Money(Orders[id].Total)} · {Orders[id].Status}";

    public static string RunTool(string name, Dictionary<string, object?> args)
    {
        if (name == "lookup_order")
        {
            var id = Convert.ToInt32(args["order_id"], CultureInfo.InvariantCulture);
            return Orders.TryGetValue(id, out var o) ? $"Order {id}: {o.Item}, total ${Money(o.Total)}. Status: {o.Status}" : $"Order {id} not found.";
        }
        if (name == "find_orders")
            return string.Join("\n", Orders.Keys.Select(OrderLine));
        if (name == "get_refund_policy") return Policy;
        if (name == "issue_refund")
        {
            var id = Convert.ToInt32(args["order_id"], CultureInfo.InvariantCulture);
            var amount = Convert.ToDouble(args["amount"], CultureInfo.InvariantCulture);
            if (!Orders.ContainsKey(id)) return $"error: order {id} not found. Nothing was refunded.";
            return $"Refund of ${Money(amount)} issued for order {id}.";
        }
        return $"error: there is no tool named '{name}'.";
    }


    public static async Task<RunResult> Run(Model model, string ticket, Action<Dictionary<string, object?>> trace)
    {
        var messages = new List<Message> { Message.User(ticket) };
        for (var turn = 0; turn < MaxTurns; turn++)
        {
            var reply = await model(System, messages, Tools, MaxTokens);
            messages.Add(new Message("assistant", null, reply.Content));
            var calls = reply.Content.Where(b => b.Type == "tool_use").ToList();
            var text = string.Concat(reply.Content.Where(b => b.Type == "text").Select(b => b.Text)).Trim();
            trace(new()
            {
                ["event"] = "model", ["stop_reason"] = reply.StopReason, ["prompt_tokens"] = StandIn.EstimateTokens(System, messages.GetRange(0, messages.Count - 1)),
                ["calls"] = calls.Select(c => (object?)new Dictionary<string, object?> { ["id"] = c.Id, ["name"] = c.Name, ["input"] = c.Input }).ToList(),
                ["text"] = text,
            });
            if (calls.Count == 0)
            {
                trace(new() { ["event"] = "answer", ["stop_reason"] = reply.StopReason, ["text"] = text });
                return new RunResult(text, true, reply.StopReason);
            }
            var toolUseId = calls[0].Id;
            var results = new List<Block>();
            foreach (var call in calls)
            {
                var output = RunTool(call.Name, call.Input!);
                trace(new()
                {
                    ["event"] = "tool", ["name"] = call.Name, ["input"] = call.Input, ["tool_use_id"] = toolUseId,
                    ["result_chars"] = output.Length, ["result"] = output[..Math.Min(120, output.Length)],
                });
                results.Add(Block.Result(toolUseId, output));
            }
            messages.Add(new Message("user", null, results));
        }
        trace(new() { ["event"] = "answer", ["stop_reason"] = "turn_limit", ["text"] = "" });
        return new RunResult($"Stopped after {MaxTurns} turns.", false, "turn_limit");
    }
}
