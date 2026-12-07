
namespace AgentLoop;

public static class ToolDesign
{
    static readonly string PolicyText = ("Refund policy, version 7. " + string.Concat(Enumerable.Repeat(
        "Section text about returns, exchanges, final sale items, partial refunds, payment methods and timelines. ", 12))).Trim();
    static readonly Dictionary<int, string> Older =
        Enumerable.Range(0, 48).ToDictionary(i => 1000 + i, i => i % 2 == 1 ? "Tea towel set" : "Stoneware mug");
    static readonly int[] Maya = [3141, 2718];

    static SortedDictionary<int, (string Item, string Status)> OrdersOf()
    {
        var rows = new SortedDictionary<int, (string, string)>(Older.ToDictionary(o => o.Key, o => (o.Value, "Delivered.")));
        foreach (var n in Maya) rows[n] = (Shop.Orders[n].Item, Shop.Orders[n].Status);
        return rows;
    }

    static (string Item, double Total, string Status) Find(string orderId) =>
        Shop.Orders.TryGetValue(int.Parse(orderId), out var o) ? o : throw new KeyNotFoundException($"{orderId}");


    public static string GetCustomer(string email)
    {
        var name = email.Split('@')[0];
        return $"{{id: cus_{name}, email: {email}, name: {char.ToUpperInvariant(name[0])}{name[1..]}, created: 2023-04-02, "
             + "marketing_opt_in: true, loyalty_tier: silver, addresses: 2, notes: none, currency: CAD, tax_region: ON}";
    }

    public static string ListOrders(string customerId) => string.Join("\n", OrdersOf().Select(r =>
        $"{{id: {r.Key}, item: {r.Value.Item}, status: {r.Value.Status}, currency: CAD, channel: web, warehouse: TOR-2, gift: false, coupon: none}}"));

    public static string GetOrder(string orderId)
    {
        var o = Find(orderId);
        return $"{{id: {orderId}, item: {o.Item}, total: {o.Total:F2}, status: {o.Status}, shipment_id: shp_{orderId}, "
             + "placed: 2026-11-18, payment: card, fulfilment: standard}";
    }

    public static string GetShipment(string shipmentId) =>
        $"{{id: {shipmentId}, carrier: Parcelway, events: 6, last_event: {Find(shipmentId["shp_".Length..]).Status}, signature: false}}";

    public static string GetPolicy() => PolicyText;


    public static string FindOrder(string customer, string hint)
    {
        var rows = OrdersOf().Reverse().ToList();
        foreach (var (n, (item, status)) in rows)
            if (hint == n.ToString() || item.Contains(hint, StringComparison.OrdinalIgnoreCase)) return $"order {n}: {item}. {status}";
        var recent = string.Join(", ", rows.Take(2).Select(r => $"{r.Key} ({r.Value.Item})"));
        return $"No order matching '{hint}' for {customer}. Recent orders: {recent}. Ask which one they mean.";
    }

    public static string CheckRefund(string orderId)
    {
        var o = Find(orderId);
        return o.Status.Contains("cracked")
            ? $"eligible: order {orderId} arrived damaged, within 30 days; refund ${o.Total:F2}, a person approves"
            : $"not eligible: order {orderId} isn't damaged; refunds are for items damaged in transit";
    }

    static string Safe(Func<string> call)
    {
        try { return call(); }
        catch (KeyNotFoundException missing) { return $"KeyError: {missing.Message}"; }
    }

    public static readonly (string Task, Func<string>[] Api, Func<string>[] Shaped)[] Tasks =
    [
        ("Where is my linen throw?",
         [() => GetCustomer("maya@example.com"), () => ListOrders("cus_maya"), () => GetOrder("2718"), () => GetShipment("shp_2718")],
         [() => FindOrder("maya", "linen throw")]),
        ("Refund order 9999 (a typo)", [() => GetOrder("9999")], [() => FindOrder("maya", "9999")]),
        ("Can my pour-over set be refunded?",
         [() => GetCustomer("maya@example.com"), () => ListOrders("cus_maya"), () => GetOrder("3141"), () => GetPolicy()],
         [() => CheckRefund("3141")]),
    ];

    public static (int Calls, int Tokens, string Last) Run(Func<string>[] calls)
    {
        var results = calls.Select(Safe).ToList();
        return (calls.Length, results.Sum(r => r.Length / 4), results[^1]);
    }

    public static bool CanContinue(string result) => !result.StartsWith("KeyError");

    public static string Plural(int n, string word) => $"{n} {word}" + (n == 1 ? "" : "s");

    public static void Show()
    {
        Console.WriteLine("Same three tasks, two tool designs (call sequences scripted to show the shape)\n");
        Console.WriteLine($"  {"task",-36} {"API-shaped",-26} task-shaped");
        int[] totals = [0, 0, 0, 0];
        string Cell((int Calls, int Tokens, string Last) r) =>
            $"{Plural(r.Calls, "call")}, {r.Tokens} tokens" + (CanContinue(r.Last) ? "" : ", stuck");
        foreach (var (task, api, shaped) in Tasks)
        {
            var a = Run(api);
            var t = Run(shaped);
            totals = [totals[0] + a.Calls, totals[1] + a.Tokens, totals[2] + t.Calls, totals[3] + t.Tokens];
            Console.WriteLine($"  {task,-36} {Cell(a),-26} {Cell(t)}");
        }
        Console.WriteLine($"  {"total",-36} {$"{Plural(totals[0], "call")}, {totals[1]} tokens",-26} {Plural(totals[2], "call")}, {totals[3]} tokens");
        Console.WriteLine("\n  The typo, both ways:");
        Console.WriteLine($"    API-shaped   {Run(Tasks[1].Api).Last}");
        Console.WriteLine($"    task-shaped  {Run(Tasks[1].Shaped).Last}");
        Console.WriteLine("\n  With dozens of tools, don't send them all: Claude's tool search loads the few a request needs.");
    }
}
