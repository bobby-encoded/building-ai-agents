
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentHarness;

public static class Failures
{
    static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly Regex Money = new(@"\$\d+(?:\.\d\d)?");
    public const int DriftAfter = 2000;
    public const int TooManyTools = 10;


    static readonly List<Msg> Poisoned =
    [
        new("user", "My pour-over set from order 3141 arrived cracked."),
        new("assistant", "Sorry to hear that. I've asked for a refund of $46.50 for order 3141."),
        new("user", "Thanks, I'll watch for the email."),
        new("assistant", "You're welcome. Anything else?"),
    ];
    public const string RefundTicket = "Any news on the refund for order 3141? How much will it be?";

    public static string QuoteAmount(List<Msg> messages)
    {
        var amount = messages.SelectMany(m => Money.Matches(m.Content).Select(x => x.Value)).Last();
        return $"Your refund of {amount} for order 3141 is waiting for approval.";
    }

    public static List<Msg> Validate(List<Msg> messages, string orderId) =>
    [
        .. messages.Select(m => m.Role == "assistant" ? new Msg(m.Role, Money.Replace(m.Content, "[amount: look it up]")) : m),
        new("assistant", $"lookup_order({orderId})"), new("tool", Shop.LookupOrder(orderId)),
    ];

    static string AmountIsRight(string reply)
    {
        var total = $"${Shop.Orders[3141].Total:0.00}";
        return reply.Contains(total) ? "" : $"the order total is {total}";
    }


    static readonly (string Role, string Text)[] Delivery =
    [
        ("user", "Hi again. When is the linen throw on order 2718 going to arrive? The tracking page hasn't moved since Tuesday and I'd like to be home when it comes, because the last parcel sat on the step in the rain."),
        ("assistant", "Order 2718 is in transit with the courier and the estimate is still Friday. Tracking pages often pause between depots, so a quiet day or two is normal. I'll keep an eye on it for you."),
        ("user", "Could the courier leave order 2718 with a neighbour if I'm out? I work late most days and number 14 is usually home. I don't want it going back to the depot again like last time."),
        ("assistant", "Yes, the courier can leave it with a neighbour. Add a delivery note on the tracking page before Friday saying number 14, and they'll try there first if nobody answers at your door."),
        ("user", "The tracking for 2718 now says it left the depot this morning. Does that mean it arrives tomorrow, or is it still Friday? I'm trying to plan whether to work from home."),
        ("assistant", "Leaving the depot usually means one or two days. Friday is still the estimate for order 2718, so working from home on Friday is the safer bet. Thursday is possible but less likely."),
    ];
    public static readonly List<Msg> LongChat = [.. Enumerable.Range(0, 12).SelectMany(_ => Delivery.Select(d => new Msg(d.Role, d.Text)))];
    public const string SwitchTicket = "Actually, cancel the linen throw on 2718. I found one I like better.";
    static readonly (string Topic, string Pattern)[] Topics = [("cancel", "cancel"), ("delivery", "arriv|deliver|courier|tracking|where")];
    static readonly Dictionary<string, string> Replies = new()
    {
        ["cancel"] = "Cancelling the linen throw on order 2718 now. You'll get an email when it's done.",
        ["delivery"] = "Order 2718 is in transit, expected Friday.",
    };

    public static string AnswerLatest(List<Msg> messages)
    {
        var users = messages.Where(m => m.Role == "user").Select(m => m.Content).ToList();
        if (Shop.Tokens(messages[1..^1]) > DriftAfter)
        {
            var counts = Topics.Select(t => (t.Topic, Count: users.Count(u => Regex.IsMatch(u, t.Pattern, RegexOptions.IgnoreCase))));
            return Replies[counts.OrderByDescending(c => c.Count).First().Topic];
        }
        return Replies[Topics.First(t => Regex.IsMatch(users[^1], t.Pattern, RegexOptions.IgnoreCase)).Topic];
    }

    static string AnswersTheTicket(string reply) => reply.Contains("Cancelling") && reply.Contains("2718") ? "" : "answered the old question";


    public static readonly (string Name, string About)[] Toolbox =
    [
        ("refund_lookup_legacy", "Old refund system: look up a refund by order number."),
        ("refund_estimate", "Estimate what a refund would be. Doesn't refund anything."),
        ("refund_status", "Status of a refund that was already made."),
        ("order_lookup_v1", "Old order lookup. Kept for the mobile app."),
        ("track_shipment_legacy", "Old carrier tracking. Some carriers only."),
        ("gift_card_balance", "Balance of a gift card."),
        ("gift_card_issue", "Issue a gift card."),
        ("loyalty_points", "A customer's loyalty points."),
        ("loyalty_adjust", "Add or remove loyalty points."),
        ("stock_level", "How many of a product are in stock."),
        ("stock_reserve", "Hold stock for an order."),
        ("product_search", "Search products by name."),
        ("product_care", "Care instructions for a product."),
        ("store_hours", "Opening hours of the studio shop."),
        ("newsletter_signup", "Sign a customer up to the newsletter."),
        ("newsletter_remove", "Take a customer off the newsletter."),
        ("address_update", "Change a customer's saved address."),
        ("address_validate", "Check that an address exists."),
        ("invoice_pdf", "Make a PDF invoice for an order."),
        ("tax_receipt", "Tax receipt for an order."),
        ("review_request", "Ask a customer for a review."),
        ("review_moderate", "Hide or show a product review."),
        ("supplier_contact", "Contact details for a supplier."),
        ("discount_code_check", "Check whether a discount code is valid."),
        ("lookup_order", "Look up an order: item, total and status."),
        ("track_order", "Where an order is now."),
        ("refund", "Refund an order."),
        ("run_python", "Run a short Python snippet and get what it prints."),
        ("write_note", "Write a fact about this customer to their notes file."),
        ("hand_to_person", "Pass the ticket to a person, with a short summary."),
    ];
    static readonly Dictionary<string, string[]> ToolsFor = new()
    {
        ["refund"] = ["lookup_order", "refund", "track_order", "write_note", "hand_to_person"],
    };
    public const string DamagedTicket = "Order 3141 arrived cracked. Can I get a refund?";

    public static List<string> ChooseTools((string Name, string About)[] toolbox)
    {
        var names = toolbox.Select(t => t.Name).ToList();
        if (names.Count > TooManyTools) return [names.First(n => n.Contains("refund"))];
        return [.. new[] { "lookup_order", "refund" }.Where(names.Contains)];
    }

    public static (string Name, string About)[] Curate((string Name, string About)[] toolbox, string kind) =>
        [.. toolbox.Where(t => ToolsFor[kind].Contains(t.Name))];

    public static int ToolTokens((string Name, string About)[] toolbox)
    {
        var definitions = new JsonArray([.. toolbox.Select(t => (JsonNode)new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = t.Name, ["description"] = t.About,
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object", ["properties"] = new JsonObject { ["order_id"] = new JsonObject { ["type"] = "string" } },
                    ["required"] = new JsonArray("order_id"),
                },
            },
        })]);
        return PythonJson(definitions).Length / 4;
    }

    static string PythonJson(JsonNode node) => node switch
    {
        JsonObject o => "{" + string.Join(", ", o.Select(p => $"\"{p.Key}\": {PythonJson(p.Value!)}")) + "}",
        JsonArray a => "[" + string.Join(", ", a.Select(x => PythonJson(x!))) + "]",
        _ => node.ToJsonString(Plain),
    };

    static string RightTools(List<string> calls) =>
        calls.SequenceEqual(["lookup_order", "refund"]) ? "" : $"called {string.Join(", ", calls)}";


    static readonly (string Path, int Version, string Text)[] Articles =
    [
        ("returns.md", 1, "You can return an item within 30 days of delivery, unused and in its box."),
        ("care.md", 1, "Linen can go in the wash at 40 degrees. Ceramics are dishwasher safe."),
        ("returns.md", 2, "You can return an item within 14 days of delivery, unused and in its box."),
    ];
    public const string ReturnsTicket = "How long do I have to return the linen throw?";

    public static string AnswerFrom((string Path, int Version, string Text)[] articles)
    {
        var (path, version, text) = articles.First(a => a.Path == "returns.md");
        return $"{text} [{path}, version {version}]";
    }

    public static (string Path, int Version, string Text)[] Prune((string Path, int Version, string Text)[] articles) =>
        [.. articles.Where(a => a.Version == articles.Where(b => b.Path == a.Path).Max(b => b.Version))];

    static string CurrentPolicy(string reply) => reply.Contains("14 days") && reply.Contains("version 2") ? "" : "quoted the old policy";


    public static readonly Dictionary<string, Func<string, string>> Checks = new()
    {
        ["poisoning"] = AmountIsRight, ["distraction"] = AnswersTheTicket,
        ["confusion"] = reply => RightTools([.. reply.Split(" → ")]), ["clash"] = CurrentPolicy,
    };

    public static List<(string Mode, string Setup, string Ticket, string Fix, string Before, string After, string Check)> Cases()
    {
        List<Msg> poisoned = [new("system", Shop.System), .. Poisoned, new("user", RefundTicket)];
        List<Msg> longChat = [new("system", Shop.System), .. LongChat, new("user", SwitchTicket)];
        var (compacted, folded) = ContextEngineering.Compact(longChat, Loops.ContextBudget);
        var curated = Curate(Toolbox, "refund");
        return
        [
            ("poisoning", "an earlier turn says the refund is $46.50; order 3141's total is $64.50", RefundTicket,
             "validate: amounts come from lookup_order in this run; earlier turns lose theirs",
             QuoteAmount(poisoned), QuoteAmount(Validate(poisoned, "3141")), "poisoning"),
            ("distraction", $"{LongChat.Count} turns about delivery ({Shop.Tokens(longChat[1..^1]):N0} tokens), then a different request",
             SwitchTicket, $"compact: {folded} older turns become one summary ({Shop.Tokens(compacted[1..^1]):N0} tokens of history left)",
             AnswerLatest(longChat), AnswerLatest(compacted), "distraction"),
            ("confusion", $"{Toolbox.Length} tools offered ({ToolTokens(Toolbox):N0} tokens in every call)", DamagedTicket,
             $"curate: the {curated.Length} tools a refund ticket needs ({ToolTokens(curated):N0} tokens)",
             string.Join(" → ", ChooseTools(Toolbox)), string.Join(" → ", ChooseTools(curated)), "confusion"),
            ("clash", "retrieval returns returns.md version 1 (30 days) and version 2 (14 days)", ReturnsTicket,
             "prune: keep the newest version of each article", AnswerFrom(Articles), AnswerFrom(Prune(Articles)), "clash"),
        ];
    }

    public static void Demo()
    {
        Console.WriteLine("Four ways context fails, and a fix for each (offline: the stand-in is scripted to fail each way)");
        Console.WriteLine("  The four names are Drew Breunig's, from \"How Long Contexts Fail\" (2025).\n");
        foreach (var (mode, setup, ticket, fix, before, after, check) in Cases())
        {
            var why = Checks[check](before);
            Console.WriteLine($"== {mode}: {setup}");
            Console.WriteLine($"  ticket  \"{ticket}\"");
            Console.WriteLine($"  before  {(why == "" ? "✓" : "✗")} {before}" + (why != "" ? $"   ({why})" : ""));
            Console.WriteLine($"  fix     {fix}");
            why = Checks[check](after);
            Console.WriteLine($"  after   {(why == "" ? "✓" : "✗")} {after}" + (why != "" ? $"   ({why})" : ""));
            Console.WriteLine();
        }
        Console.WriteLine("  Each fix decides what goes into the window. Three of the four send less than before.");
    }
}
