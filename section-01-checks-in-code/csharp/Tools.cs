
using System.Text.Json.Nodes;

namespace AgentLoop;

public sealed record Field(string Name, string Type, string Description);

public sealed record AgentTool(
    string Name,
    string Description,
    Field[] Fields,
    string[] Required,
    Func<JsonObject, string> Run,
    bool NeedsApproval = false,
    Func<JsonObject, string?>[]? Checks = null)
{
    public JsonObject Schema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(Fields.Select(f => KeyValuePair.Create<string, JsonNode?>(
            f.Name, new JsonObject { ["type"] = f.Type, ["description"] = f.Description }))),
        ["required"] = new JsonArray(Required.Select(r => (JsonNode?)r).ToArray()),
    };
}

public static class Shop
{
    public static readonly Dictionary<int, (string Item, double Total, string Status)> Orders = new()
    {
        [3141] = ("Ceramic pour-over set", 64.5, "Delivered yesterday. Customer says it arrived cracked."),
        [2718] = ("Linen throw blanket", 119.0, "In transit, expected Friday."),
    };

    public static readonly List<string> AuditLog = [];

    static string LookupOrder(JsonObject args)
    {
        var id = (int)args["order_id"]!;
        return Orders.TryGetValue(id, out var o)
            ? $"Order {id}: {o.Item}, total ${o.Total:F2}. Status: {o.Status}"
            : $"Order {id} not found.";
    }

    static string GetRefundPolicy(JsonObject _) =>
        "Items damaged in transit get a full refund within 30 days of delivery. "
        + "The refund amount must equal the order total.";

    static string IssueRefund(JsonObject args)
    {
        var (id, amount) = ((int)args["order_id"]!, (double)args["amount"]!);
        AuditLog.Add($"REFUND order={id} amount={amount:F2}");
        return $"Refund of ${amount:F2} issued for order {id}. Reference RF-{id}.";
    }

    static string? RefundMatchesOrder(JsonObject args)
    {
        var (id, amount) = ((int)args["order_id"]!, (double)args["amount"]!);
        if (!Orders.TryGetValue(id, out var o)) return $"order {id} does not exist";
        return Math.Round(amount, 2) != Math.Round(o.Total, 2)
            ? $"amount {amount:F2} does not equal the order total {o.Total:F2}"
            : null;
    }

    public static readonly AgentTool[] Tools =
    [
        new("lookup_order",
            "Look up one order by its numeric id. Returns the item, the total paid and the delivery "
            + "status. Use this before answering any question about a specific order.",
            [new("order_id", "integer", "The order number, digits only, e.g. 3141.")],
            ["order_id"],
            LookupOrder),
        new("get_refund_policy",
            "Return the refund policy. Use this before promising or issuing any refund.",
            [], [],
            GetRefundPolicy),
        new("issue_refund",
            "Refund an order to the original payment method. Irreversible. Only call it after "
            + "lookup_order and get_refund_policy confirm the order qualifies. A human approves every call.",
            [new("order_id", "integer", "The order being refunded."),
             new("amount", "number", "Dollars; must equal the order total.")],
            ["order_id", "amount"],
            IssueRefund,
            NeedsApproval: true,
            Checks: [RefundMatchesOrder]),
    ];

    public static string? Validate(AgentTool tool, JsonObject args)
    {
        foreach (var name in tool.Required)
            if (!args.ContainsKey(name)) return $"missing required field '{name}'";

        foreach (var (name, value) in args)
        {
            var field = tool.Fields.FirstOrDefault(f => f.Name == name);
            if (field is null) return $"unknown field '{name}'";
            if (!HasType(value, field.Type)) return $"field '{name}' must be {field.Type}";
        }

        foreach (var check in tool.Checks ?? [])
            if (check(args) is { } problem) return problem;
        return null;
    }

    static bool HasType(JsonNode? value, string type)
    {
        if (value is not JsonValue v) return false;
        var kind = v.GetValueKind();
        var raw = v.ToJsonString();
        return type switch
        {
            "integer" => kind == System.Text.Json.JsonValueKind.Number && !raw.Contains('.') && !raw.Contains('e'),
            "number" => kind == System.Text.Json.JsonValueKind.Number,
            "string" => kind == System.Text.Json.JsonValueKind.String,
            "boolean" => kind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False,
            _ => false,
        };
    }
}
