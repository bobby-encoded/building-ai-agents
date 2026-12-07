
using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Frameworks;

public static class Shop
{
    static readonly Dictionary<int, (string Item, double Total, string Status)> Orders = new()
    {
        [3141] = ("Ceramic pour-over set", 64.50, "Delivered yesterday. Damaged in transit."),
        [2718] = ("Linen throw blanket", 119.00, "In transit, expected Friday."),
    };
    public const string Policy = "Items damaged in transit get a full refund within 30 days of delivery. Card refunds take 5-7 business days.";
    public const string Instructions = "You are Ladle & Loom's support agent. Look up the order and read the refund policy before any refund. "
        + "When the policy allows a refund, call issue_refund: a person approves it before any money moves. Answer in one or two sentences.";
    public static readonly List<string> Refunds = [];

    static string Money(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    [Description("Look up one order by its number. Returns the item, the total paid and the delivery status.")]
    public static string LookupOrder(int order_id) =>
        Orders.TryGetValue(order_id, out var o) ? $"Order {order_id}: {o.Item}, total ${Money(o.Total)}. Status: {o.Status}" : $"Order {order_id} not found.";

    [Description("Return the refund policy. Read it before promising or issuing any refund.")]
    public static string GetRefundPolicy() => Policy;

    [Description("Refund an order to the original payment method. Irreversible. Amount must equal the order total.")]
    public static string IssueRefund(int order_id, double amount)
    {
        if (!Orders.TryGetValue(order_id, out var o) || !o.Status.Contains("Damaged")) return $"Refused: order {order_id} isn't eligible.";
        if (Math.Round(amount, 2) != o.Total) return $"Refused: the amount must equal the order total ${Money(o.Total)}.";
        if (Refunds.Any(r => r.StartsWith($"{order_id}:"))) return $"Refused: order {order_id} was already refunded.";
        Refunds.Add($"{order_id}:{Money(amount)}");
        return $"Refunded ${Money(amount)} for order {order_id}. Reference RF-{order_id}.";
    }

    public static object NextStep(string ticket, Dictionary<string, string> done)
    {
        var m = Regex.Match(ticket, @"\b(\d{4})\b");
        if (!m.Success) return "Which order is this about? Please share the order number.";
        var orderId = int.Parse(m.Groups[1].Value);
        if (!done.TryGetValue("lookup_order", out var lookup)) return ("lookup_order", new Dictionary<string, object?> { ["order_id"] = orderId });
        if (lookup.Contains("not found")) return $"I can't find order {orderId}. Could you check the number?";
        if (!Regex.IsMatch(ticket, "refund|cracked|broken", RegexOptions.IgnoreCase)) return $"Order {orderId}: {lookup.Split("Status: ", 2)[1]}";
        if (!done.ContainsKey("get_refund_policy")) return ("get_refund_policy", new Dictionary<string, object?>());
        var total = double.Parse(Regex.Match(lookup, @"total \$(\d+\.\d{2})").Groups[1].Value, CultureInfo.InvariantCulture);
        if (!done.TryGetValue("issue_refund", out var refund))
            return ("issue_refund", new Dictionary<string, object?> { ["order_id"] = orderId, ["amount"] = total });
        return refund.StartsWith("Refunded")
            ? $"Your refund of ${Money(total)} for order {orderId} is on its way. It reaches your card in 5-7 business days."
            : "A person from our team will follow up today.";
    }
}
