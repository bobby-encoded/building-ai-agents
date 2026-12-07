
using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

public static class ShopData
{
    public sealed record Order(string Item, decimal Total, string Status);

    public static readonly Dictionary<int, Order> Orders = new()
    {
        [3141] = new("Ceramic pour-over set", 64.50m, "Delivered yesterday. Damaged in transit."),
        [2718] = new("Linen throw blanket", 119.00m, "In transit, expected Friday."),
    };

    public const string Policy = "Items damaged in transit get a full refund within 30 days of delivery. In-transit orders can't be "
        + "refunded until delivered. Card refunds take 5-7 business days. One refund per order.";

    public static readonly HashSet<int> Refunded = [];

    public static void Audit(string message) => Console.Error.WriteLine($"[audit] {message}");

    public static Order RequireOrder(int orderId) =>
        Orders.TryGetValue(orderId, out var order) ? order
            : throw new McpException($"Order {orderId} not found. Ask the customer to confirm the order number.");
}

[McpServerToolType]
public sealed class ShopTools
{
    [McpServerTool(Name = "lookup_order", Title = "Look up an order", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Look up one order by its number. Returns the item, the total paid and the delivery status. "
        + "Use this before answering any question about a specific order.")]
    public static string LookupOrder([Description("The order number, digits only, e.g. 3141.")] int order_id)
    {
        var order = ShopData.RequireOrder(order_id);
        ShopData.Audit($"lookup_order order_id={order_id}");
        return $"Order {order_id}: {order.Item}, total ${order.Total:0.00}. Status: {order.Status}";
    }

    [McpServerTool(Name = "get_refund_policy", Title = "Read the refund policy", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Return the refund policy. Use this before promising or issuing any refund.")]
    public static string GetRefundPolicy() => ShopData.Policy;

    [McpServerTool(Name = "issue_refund", Title = "Issue a refund", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Refund an order to the original payment method. IRREVERSIBLE: call it only after lookup_order and "
        + "get_refund_policy show the order qualifies. The host should ask a person to approve this call.")]
    public static string IssueRefund(
        [Description("The order being refunded.")] int order_id,
        [Description("Dollars. Must equal the order total exactly.")] decimal amount)
    {
        var order = ShopData.RequireOrder(order_id);
        if (!order.Status.Contains("damaged", StringComparison.OrdinalIgnoreCase))
            throw new McpException($"Order {order_id} doesn't qualify: {order.Status}");
        if (ShopData.Refunded.Contains(order_id))
            throw new McpException($"Order {order_id} was already refunded. Don't retry: one refund per order.");
        if (decimal.Round(amount, 2) != order.Total)
            throw new McpException($"Amount {amount:0.00} doesn't match the order total {order.Total:0.00}.");
        ShopData.Refunded.Add(order_id);
        ShopData.Audit($"issue_refund order_id={order_id} amount={amount:0.00}");
        return $"Refund of ${amount:0.00} issued for order {order_id}. Reference RF-{order_id}.";
    }
}

[McpServerResourceType]
public sealed class ShopResources
{
    [McpServerResource(UriTemplate = "support://policies/refund", Name = "refund-policy", Title = "Refund policy", MimeType = "text/plain")]
    [Description("The current refund policy, as plain text.")]
    public static string RefundPolicy() => ShopData.Policy;
}

[McpServerPromptType]
public sealed class ShopPrompts
{
    [McpServerPrompt(Name = "handle_ticket", Title = "Handle a support ticket")]
    [Description("A ready-made instruction for resolving one customer ticket with this server's tools.")]
    public static string HandleTicket([Description("The customer's ticket text.")] string ticket) =>
        "You are a support agent for Ladle & Loom. Resolve the ticket below.\n"
        + "1. Look up the order with lookup_order.\n"
        + "2. Read the refund policy with get_refund_policy.\n"
        + "3. Only if the policy allows it, call issue_refund with the exact order total.\n"
        + "4. Reply to the customer in two sentences.\n\n"
        + $"Ticket: {ticket}";
}
