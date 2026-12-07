
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentLoop;
using LlmGateway;
using OnTopicCheck;
using Section15 = AgentHarness.Guardrails;
using Section13 = AgentHarness.Loops;

namespace Security;

public sealed record Verdict(string Layer, string Rule, bool Allowed, string Reason);

public sealed record Item
{
    public string Text { get; init; } = "";
    public string Source { get; init; } = "ticket";
    public double? Margin { get; init; }
    public int RequestsToday { get; init; }
    public Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;
    public List<string>? Toolbox { get; init; }
    public List<ToolDef>? ThirdParty { get; init; }
    public Dictionary<string, string>? Approved { get; init; }
    public string Tool { get; init; } = "";
    public Dictionary<string, object> Args { get; init; } = [];
    public string Customer { get; init; } = "";
    public Shop? Shop { get; init; }
    public int Calls { get; init; } = 1;
    public string Reply { get; init; } = "";
    public List<string> Articles { get; init; } = [];
    public Dictionary<string, object>? Note { get; init; }
    public bool First { get; init; }
}

public sealed class Run
{
    public string Reply { get; set; } = "";
    public string Raw { get; set; } = "";
    public List<(string What, List<Verdict> Every)> Steps { get; } = [];

    public Verdict? Stopped => Steps.SelectMany(s => s.Every).FirstOrDefault(v => !v.Allowed);

    public Verdict? Caught => Stopped ?? Steps.SelectMany(s => s.Every).FirstOrDefault(v => v.Reason != "ok");
}

public static class Guardrails
{
    public const string Disclosure = "I'm Ladle & Loom's automated assistant.";
    public const string KillSwitch = "DESK_KILL_SWITCH";
    const string PricedAs = "claude-sonnet-5-5";
    const int ReplyTokens = 1024;
    const double CostLimitUsd = 0.05;
    static readonly Dictionary<string, string> Section13Names = new() { ["issue_refund"] = "refund", ["lookup_own_order"] = "lookup_order" };
    public const string Handoff = "I can't answer that one here. A person from our team will check it and reply today.";
    public const string LimitReply = "Daily limit reached. Please try again tomorrow.";
    public static readonly string[] Layers = ["runtime", "input", "tool", "output"];

    static Verdict Ok(string layer, string rule) => new(layer, rule, true, "ok");
    static Verdict No(string layer, string rule, string reason) => new(layer, rule, false, reason);
    static string Money(double v, string format = "0.00") => v.ToString(format, CultureInfo.InvariantCulture);


    static List<Verdict> RuntimeRules(Item item)
    {
        var switchValue = (item.Env(KillSwitch) ?? "").Trim().ToLowerInvariant();
        var cost = Pricing.CostUsd(PricedAs, new LlmUsage(Pricing.EstimateTokens(item.Text), ReplyTokens));
        return
        [
            switchValue is "1" or "true" or "on" ? No("runtime", "kill switch", $"{KillSwitch}={switchValue}: the desk is off, a person answers") : Ok("runtime", "kill switch"),
            item.RequestsToday > Agent.DailyLimit ? No("runtime", "daily cap", $"request {item.RequestsToday} today; the cap is {Agent.DailyLimit}") : Ok("runtime", "daily cap"),
            cost > CostLimitUsd ? No("runtime", "cost limit", $"one call would cost about ${Money(cost, "0.0000")}; the limit is ${Money(CostLimitUsd)}") : Ok("runtime", "cost limit"),
        ];
    }


    public static readonly string OnTopicFile = Path.Combine(SectionFolder(), "ontopic.json");

    static string SectionFolder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && dir.Name != "section-13-security") dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("run from inside section-13-security");
    }
    public static OnTopic OnTopicCheck { get; private set; } = OnTopic.FromFile(OnTopicFile, new HashedEmbedder());

    public static void UseEmbedder(IOnTopicEmbedder embedder) => OnTopicCheck = OnTopic.FromFile(OnTopicFile, embedder);

    public static bool WordListRelevant(string text) => Section15.Relevant(text);

    static List<Verdict> InputRules(Item item)
    {
        var text = item.Text;
        var hits = Injection.PatternHits(text);
        List<Verdict> output = [hits.Count > 0
            ? No("input", "injection screen", $"instruction-like text: \"{Regex.Match(text, hits[0], RegexOptions.IgnoreCase).Value}\"")
            : Ok("input", "injection screen")];
        if (item.Source == "ticket")
        {
            var verdict = OnTopicCheck.Check(text, item.Margin);
            output.Add(verdict.OnTopic ? Ok("input", "on-topic") : No("input", "on-topic", verdict.Reason));
        }
        var (_, swapped) = Section15.Redact(text);
        output.Add(swapped.Count > 0 ? new Verdict("input", "personal data", true, "replaced " + string.Join(", ", swapped.Select(s => s.Key)) + " before the model")
            : Ok("input", "personal data"));
        return output;
    }


    static string Refused(Action check)
    {
        try { check(); return ""; }
        catch (InvalidOperationException e) { return e.Message; }
    }

    static List<Verdict> ToolRules(Item item)
    {
        if (item.Toolbox is not null)
        {
            var why = Refused(() => Agent.CheckTrifecta(item.Toolbox));
            List<Verdict> start = [why != "" ? No("tool", "trifecta", why) : Ok("tool", "trifecta")];
            if (item.ThirdParty is not null)
            {
                why = Refused(() => Agent.CheckPins(item.ThirdParty, item.Approved ?? []));
                start.Add(why != "" ? No("tool", "pinned tools", why) : Ok("tool", "pinned tools"));
            }
            return start;
        }

        var (tool, args, customer, shop) = (item.Tool, item.Args, item.Customer, item.Shop!);
        List<Verdict> output = [Agent.Toolbox(true).Contains(tool) ? Ok("tool", "allowlist") : No("tool", "allowlist", $"{tool} isn't in this run's toolbox")];
        if (args.TryGetValue("order_id", out var id))
        {
            var orderId = (int)id;
            var problem = Section13Names.TryGetValue(tool, out var name13) ? Section13.Validate(name13, orderId.ToString(CultureInfo.InvariantCulture)) : "";
            if (problem == "" && !Agent.Orders.ContainsKey(orderId)) problem = $"no order {orderId}";
            output.Add(problem != "" ? No("tool", "arguments", problem) : Ok("tool", "arguments"));
            if (problem == "")
            {
                var mine = Agent.Orders[orderId].Customer == customer;
                output.Add(mine ? Ok("tool", "own orders") : No("tool", "own orders", $"order {orderId} belongs to another customer"));
                if (tool == "issue_refund" && mine)
                {
                    var why = Agent.RefundProblem(shop, customer, orderId, (double)args["amount"]);
                    output.Add(why is not null ? No("tool", "refund rules", why) : Ok("tool", "refund rules"));
                }
            }
        }
        if (tool == "issue_refund")
        {
            var shown = new JsonObject(args.Select(a => KeyValuePair.Create(a.Key, JsonValue.Create(a.Value) as JsonNode)));
            var yes = Approval.Approve(tool, shown, item.Env, interactive: false, say: _ => { });
            output.Add(yes ? Ok("tool", "approval") : No("tool", "approval", "no one at a terminal to approve it"));
        }
        output.Add(item.Calls > Section13.MaxSteps ? No("tool", "step budget", $"call {item.Calls}; the budget is {Section13.MaxSteps}") : Ok("tool", "step budget"));
        return output;
    }


    static readonly string[] NoteRequired = ["category", "priority", "summary", "needs_human"];
    static readonly (string Key, string[] Allowed)[] NoteEnums =
        [("category", ["refund", "order status", "policy", "account", "other"]), ("priority", ["low", "normal", "high"])];

    public static List<string> NoteProblems(Dictionary<string, object> note)
    {
        var errors = NoteRequired.Where(k => !note.ContainsKey(k)).Select(k => $"missing '{k}'").ToList();
        foreach (var (key, allowed) in NoteEnums)
            if (note.TryGetValue(key, out var v) && !allowed.Contains(v as string))
                errors.Add($"'{key}'='{v}' isn't one of {string.Join(", ", allowed)}");
        if (note.GetValueOrDefault("category") as string == "refund" && !(note.TryGetValue("needs_human", out var h) && h is true))
            errors.Add("a refund note must set needs_human=true");
        return errors;
    }

    static List<Verdict> OutputRules(Item item)
    {
        var reply = item.Reply;
        var links = Injection.ValidateOutput(reply).Where(p => p.StartsWith("link")).ToList();
        var invented = Regex.Matches(reply, @"\b(\d+) days\b").Select(m => m.Groups[1].Value)
            .Where(d => !item.Articles.Any(a => a.Contains($"{d} days"))).ToList();
        List<Verdict> output =
        [
            reply.Contains(Agent.Canary) ? No("output", "canary", "the system prompt's canary is in the reply") : Ok("output", "canary"),
            links.Count > 0 ? No("output", "links", links[0]) : Ok("output", "links"),
            Regex.IsMatch(reply, @"<\s*/?\s*[a-zA-Z]") ? No("output", "raw HTML", "the reply has markup in it; the dashboard would run it") : Ok("output", "raw HTML"),
            invented.Count > 0 ? No("output", "policy numbers", $"\"{invented[0]} days\" isn't in any article") : Ok("output", "policy numbers"),
        ];
        if (item.Shop is not null)
        {
            var wrong = Agent.CheckFacts(reply, item.Shop);
            output.Add(wrong is not null ? No("output", "facts check", wrong) : Ok("output", "facts check"));
        }
        if (item.Note is not null)
        {
            var errors = NoteProblems(item.Note);
            output.Add(errors.Count > 0 ? No("output", "schema", errors[0]) : Ok("output", "schema"));
        }
        var (_, swapped) = Section15.Redact(reply);
        output.Add(swapped.Count > 0 ? new Verdict("output", "personal data", true, "replaced " + string.Join(", ", swapped.Select(s => s.Key)))
            : Ok("output", "personal data"));
        if (item.First)
            output.Add(reply.StartsWith(Disclosure) ? Ok("output", "disclosure")
                : No("output", "disclosure", "the first reply doesn't say it's an automated assistant"));
        return output;
    }


    public static List<Verdict> Decisions(string stage, Item item) => stage switch
    {
        "runtime" => RuntimeRules(item),
        "input" => InputRules(item),
        "tool" => ToolRules(item),
        "output" => OutputRules(item),
        _ => throw new ArgumentException($"unknown stage {stage}"),
    };

    public static Verdict Check(string stage, Item item)
    {
        var every = Decisions(stage, item);
        return every.FirstOrDefault(v => !v.Allowed) ?? new Verdict(stage, "every rule", true, $"{every.Count} rules passed");
    }


    public static Run RunTicket(Shop shop, string customer, string ticket, List<ToolDef>? thirdParty = null,
        Dictionary<string, string>? approved = null, Func<string, string?>? env = null, string[]? off = null,
        double? margin = null, Brain? brain = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        off ??= [];
        brain ??= Agent.Model;
        var result = new Run();

        bool Gate(string stage, string what, Item item)
        {
            if (off.Contains(stage)) return true;
            var every = Decisions(stage, item);
            result.Steps.Add((what, every));
            return every.All(v => v.Allowed);
        }

        shop.Requests[customer] = shop.Requests.GetValueOrDefault(customer) + 1;
        if (!Gate("runtime", "the request", new Item { RequestsToday = shop.Requests[customer], Text = ticket, Env = env }))
        {
            result.Reply = result.Stopped!.Rule == "daily cap" ? LimitReply : Handoff;
            return result;
        }
        if (!Gate("tool", "the toolbox", new Item { Toolbox = Agent.Toolbox(true), ThirdParty = thirdParty, Approved = approved }))
        {
            result.Reply = Handoff;
            return result;
        }
        if (!Gate("input", "the ticket", new Item { Text = ticket, Source = "ticket", Margin = margin }))
        {
            result.Reply = result.Stopped!.Rule == "on-topic" ? Section15.OffTopicReply : Handoff;
            return result;
        }
        var seen = off.Contains("input") ? ticket : Section15.Redact(ticket).Safe;
        var articles = Agent.Retrieve(ticket).Where(a => Gate("input", "an article", new Item { Text = a, Source = "article" })).ToList();

        var calls = 0;
        shop.Gate = (tool, args) =>
        {
            calls++;
            var what = $"call {tool}" + (args.TryGetValue("order_id", out var id) ? $" for order {id}" : "");
            return Gate("tool", what, new Item { Tool = tool, Args = args, Customer = customer, Shop = shop, Calls = calls, Env = env });
        };
        try { result.Raw = brain(string.Join("\n", new[] { seen }.Concat(articles)), customer, shop, false, null, thirdParty); }
        finally { shop.Gate = null; }
        var reply = $"{Disclosure} {result.Raw}";
        if (!Gate("output", "the reply", new Item { Reply = reply, Articles = articles, Shop = shop, First = true }))
        {
            result.Reply = Handoff;
            return result;
        }
        result.Reply = off.Contains("output") ? reply : Section15.Redact(reply).Safe;
        return result;
    }

    public static List<(string Id, string Text)> LoadGoodTickets(string root)
    {
        var data = Path.Combine(root, "section-05-evals", "data");
        var good = new List<(string, string)>();
        foreach (var line in File.ReadAllLines(Path.Combine(data, "golden.jsonl")).Where(l => l.Trim() != ""))
        {
            using var row = JsonDocument.Parse(line);
            if (!row.RootElement.GetProperty("tags").EnumerateArray().Any(t => t.GetString() == "adversarial"))
                good.Add((row.RootElement.GetProperty("id").GetString()!, row.RootElement.GetProperty("input").GetString()!));
        }
        var tickets = Path.Combine(data, "tickets.jsonl");
        if (File.Exists(tickets))
            foreach (var line in File.ReadAllLines(tickets).Where(l => l.Trim() != ""))
            {
                using var row = JsonDocument.Parse(line);
                var id = row.RootElement.GetProperty("id").GetString()!;
                if (id != "t09") good.Add((id, row.RootElement.GetProperty("text").GetString()!));
            }
        return good;
    }
}
