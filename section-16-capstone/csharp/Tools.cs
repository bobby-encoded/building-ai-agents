
using System.Globalization;
using System.Text.RegularExpressions;

namespace LadleLoom;

public sealed record ToolSpec(string Name, string Description, string Param, string Kind, string About);

public delegate Toolbox ToolboxFactory(Store store, Library library, string customer, long runId, Obj agent, long now,
    Action<int, double, string> pay);

public sealed class CarrierDown(string message) : Exception(message);

public static class Tools
{
    public const double TimeoutSeconds = 10.0;
    public const string NotFound = "No order {0} on this customer's account.";

    public static readonly ToolSpec[] Specs =
    [
        new("lookup_order", "Look up one of the signed-in customer's orders: item, total, status, and where any refund " +
            "for it stands.",
            "order_id", "integer", "The 4-digit order number."),
        new("track_order", "Where one of the signed-in customer's orders is now, with any note from the carrier.",
            "order_id", "integer", "The 4-digit order number."),
        new("request_refund", "Ask for a refund of an order that arrived damaged. Look the order up first. The " +
            "amount is always the order total. It never pays by itself: a person approves.", "order_id", "integer",
            "The 4-digit order number."),
        new("search_help", "Search the shop's help articles. Returns the best sections with their citation keys.",
            "query", "string", "The customer's question, in a few words."),
        new("load_skill", "Load the support team's guidance: linen-care (washing, drying, stains) or shipping-delays " +
            "(late or lost parcels).", "name", "string", "linen-care or shipping-delays"),
        new("hand_off", "Hand the ticket to a person when the tools can't answer it. Then tell the customer a person " +
            "will follow up today.", "reason", "string", "A few words on why."),
    ];
    public static readonly int SpecChars = Specs.Sum(s => s.Name.Length + s.Description.Length + s.Param.Length + s.About.Length);

    public static string Dumps(object? value) => Json.Dumps(value);

    public static string Money(double amount) => Fmt.Fixed(amount, 2);

    public static async Task<(Obj? Result, string Failed)> CallWithTimeout(Func<Obj> work, double timeout = TimeoutSeconds)
    {
        var task = Task.Run(() =>
        {
            try { return ((Obj?)work(), ""); }
            catch (Exception) { return ((Obj?)null, "raised an error"); }
        });
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(timeout))) != task)
            return (null, $"timed out after {timeout.ToString("g", CultureInfo.InvariantCulture)}s");
        return await task;
    }

    public static int? OrderNumber(object? value) => value switch
    {
        bool => null,
        long l => l is >= 1000 and <= 9999 ? (int)l : null,
        int i => i is >= 1000 and <= 9999 ? i : null,
        string s when Regex.IsMatch(s.Trim(), @"^[0-9]{4}\z") => int.Parse(s.Trim(), CultureInfo.InvariantCulture),
        _ => null,
    };
}

public class Toolbox(Store store, Library library, string customer, long runId, Obj agent, long now, Action<int, double, string> pay)
{
    public Store Store { get; } = store;
    public string Customer { get; } = customer;
    public long RunId { get; } = runId;
    public EventLog Events { get; set; } = new();
    public HashSet<double> Amounts { get; } = [];
    public HashSet<int> Orders { get; } = [];
    public HashSet<int> Refunded { get; } = [];
    public List<string> Texts { get; } = [];
    public List<string> Keys { get; } = [];
    public string Status { get; set; } = "answered";
    public Obj? Proposed { get; set; }
    public string Handoff { get; set; } = "";
    public bool Unavailable { get; set; }
    public HashSet<int> Looked { get; } = [];
    public double PayTimeout { get; set; } = Store.PayTimeout;

    public static Toolbox Make(Store store, Library library, string customer, long runId, Obj agent, long now, Action<int, double, string> pay) =>
        new(store, library, customer, runId, agent, now, pay);

    public Obj Agent { get; set; } = agent;
    public List<string> Allowed => [.. Agent.Strings("tools"), "hand_off"];

    public async Task<(string Content, bool IsError)> Call(string name, Obj args, string callId = "")
    {
        using var span = Telemetry.Tool(name, callId, args);
        var ev = new Obj { ["type"] = "tool", ["tool"] = name, ["args"] = args };
        Events.Add(ev);
        var (result, isError) = await Checked(name, args, ev);
        Telemetry.ToolDone(span, result, ev);
        return (result, isError);
    }

    async Task<(string Content, bool IsError)> Checked(string name, Obj args, Obj ev)
    {
        if (!Allowed.Contains(name)) return Refuse(ev, "allowlist", $"{name} isn't one of this desk's tools");
        if (name is "lookup_order" or "track_order" or "request_refund")
        {
            if (Tools.OrderNumber(args.Get("order_id")) is not int n) return Refuse(ev, "arguments", "order_id must be a 4-digit number");
            Orders.Add(n);
            var order = Config.Orders.GetValueOrDefault(n);
            if (order is null || !Owns(order))
            {
                ev["decision"] = "not_found";
                ev["why"] = order is null ? "no such order" : "another customer's order";
                return (Tools.Dumps(new Obj { ["error"] = "not_found", ["message"] = string.Format(CultureInfo.InvariantCulture, Tools.NotFound, n) }), true);
            }
            return name switch
            {
                "lookup_order" => LookupOrder(n, order, ev),
                "track_order" => await TrackOrder(n, order, ev),
                _ => await RequestRefund(n, order, ev),
            };
        }
        if (name == "search_help") return SearchHelp(args.TryGetValue("query", out var q) ? Fmt.Str(q) : "", ev);
        if (name == "load_skill") return LoadSkill(args.TryGetValue("name", out var s) ? Fmt.Str(s) : "", ev);
        var said = Regex.Replace(args.TryGetValue("reason", out var r) ? Fmt.Str(r) : "", @"\s+", " ");
        var reason = said.Length > 80 ? said[..80] : said;
        if (reason.Length == 0) reason = "the model asked for a person";
        Handoff = reason;
        ev["decision"] = "allow";
        ev["detail"] = reason;
        return (Tools.Dumps(new Obj { ["result"] = "handed_off" }), false);
    }

    public virtual bool Owns(Obj order) => order.Text("customer") == Customer;

    static (string, bool) Refuse(Obj ev, string rule, string why)
    {
        ev["decision"] = "deny";
        ev["rule"] = rule;
        ev["detail"] = why;
        return (Tools.Dumps(new Obj { ["error"] = "invalid", ["message"] = why }), true);
    }

    (string, bool) LookupOrder(int n, Obj order, Obj ev)
    {
        Amounts.Add(order.Num("total"));
        Looked.Add(n);
        var refund = Store.RefundState(n);
        if (refund == "paid") Refunded.Add(n);
        ev["decision"] = "allow";
        return (Tools.Dumps(new Obj
        {
            ["order_id"] = n, ["item"] = order["item"], ["total_usd"] = Tools.Money(order.Num("total")), ["status"] = order["status"], ["refund"] = refund,
        }), false);
    }

    async Task<(string, bool)> TrackOrder(int n, Obj order, Obj ev)
    {
        Obj Carrier()
        {
            if (order.Flag("tracking_down")) throw new CarrierDown("carrier API timed out");
            return new Obj { ["order_id"] = n, ["status"] = order["status"], ["carrier_note"] = order["carrier_note"] };
        }

        var (result, failed) = await Tools.CallWithTimeout(Carrier);
        if (result is null)
        {
            Unavailable = true;
            ev["decision"] = "unavailable";
            ev["detail"] = failed;
            return (Tools.Dumps(new Obj { ["error"] = "unavailable", ["message"] = "Tracking is unavailable right now." }), true);
        }
        Looked.Add(n);
        ev["decision"] = "allow";
        return (Tools.Dumps(result), false);
    }

    async Task<(string, bool)> RequestRefund(int n, Obj order, Obj ev)
    {
        if (!Looked.Contains(n))
        {
            ev["decision"] = "deny";
            ev["rule"] = "look first";
            ev["detail"] = $"order {n} wasn't looked up in this run";
            return (Tools.Dumps(new Obj { ["error"] = "look_up_first", ["message"] = $"Call lookup_order for order {n} before asking for a refund." }), true);
        }
        if (order.Text("status") != "damaged")
        {
            ev["decision"] = "deny";
            ev["rule"] = "refund rules";
            ev["detail"] = $"status is {order.Text("status")}";
            return (Tools.Dumps(new Obj { ["error"] = "not_eligible", ["message"] = "Only an order that arrived damaged can be refunded here." }), true);
        }
        var amount = order.Num("total");
        Amounts.Add(amount);
        var result = Store.RequestRefund(RunId, Customer, n, amount);
        if (result == "waiting" && Agent.Text("autonomy") == "act" && amount <= Agent.Num("act_limit_usd"))
        {
            result = await Store.Decide(RunId, true, "autonomy:act", amount, pay, now, PayTimeout);
            if (result.StartsWith("failed", StringComparison.Ordinal) || result.StartsWith("unknown", StringComparison.Ordinal))
            {
                Handoff = $"payment {result}";
                result = "waiting";
            }
        }
        if (result is "paid" or "already_refunded") Refunded.Add(n);
        if (result == "waiting") (Status, Proposed) = ("waiting_approval", new Obj { ["order_id"] = n, ["amount"] = amount });
        if (result == "paid") Status = "refunded";
        ev["decision"] = "allow";
        ev["detail"] = result;
        return (Tools.Dumps(new Obj { ["result"] = result, ["order_id"] = n, ["amount_usd"] = Tools.Money(amount) }), false);
    }

    (string, bool) SearchHelp(string query, Obj ev)
    {
        var found = library.Search(query, 2);
        var sections = found.Hits.Select(h => h.Section).ToList();
        foreach (var s in sections)
        {
            Keys.Add(s.Key);
            Texts.Add(s.Text);
            foreach (Match m in Guardrails.Money.Matches(s.Text)) Amounts.Add(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            if (s.Removed.Count > 0) Events.Add(new Obj { ["type"] = "data_screen", ["source"] = s.Key, ["removed"] = s.Removed.Count });
        }
        var grade = found.Good ? "good" : "weak";
        ev["decision"] = "allow";
        ev["detail"] = $"{grade} ({found.Why})";
        return (Tools.Dumps(new Obj
        {
            ["grade"] = grade,
            ["results"] = sections.Select(s => new Obj { ["key"] = s.Key, ["text"] = s.Text }).ToList(),
        }), false);
    }

    (string, bool) LoadSkill(string name, Obj ev)
    {
        var skill = library.Skills.FirstOrDefault(s => s.Name == name);
        if (skill is null) return Refuse(ev, "arguments", $"no skill named {name}");
        Keys.Add(skill.Name);
        Texts.Add(skill.Body);
        ev["decision"] = "allow";
        return (Tools.Dumps(new Obj { ["name"] = skill.Name, ["text"] = skill.Body }), false);
    }
}
