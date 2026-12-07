
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RagCitations;

namespace LlmGateway;

public sealed record Labelled(string Id, string Text, string Route, string Tier, string Note);

public sealed record Decision(string Route, string Reason, Dictionary<string, double> Scores);

public interface IEmbedder
{
    string Name { get; }

    Task<List<double[]>> Embed(IReadOnlyList<string> texts);
}

public sealed class HashedEmbedder : IEmbedder
{
    public string Name => $"hashed-trigram-{Embeddings.HashDim}";

    public Task<List<double[]>> Embed(IReadOnlyList<string> texts) => Task.FromResult(texts.Select(Embeddings.Hashed).ToList());
}

public sealed class OllamaEmbedder(string? model = null) : IEmbedder
{
    public string Name { get; } = model ?? SemanticRouter.LocalEmbedModel;

    public async Task<List<double[]>> Embed(IReadOnlyList<string> texts)
    {
        JsonNode body = await SemanticRouter.PostJson("/embeddings", new JsonObject
        {
            ["model"] = Name,
            ["input"] = new JsonArray(texts.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
        });
        return body["data"]!.AsArray()
            .OrderBy(d => d!["index"]!.GetValue<int>())
            .Select(d => Embeddings.Normalize(d!["embedding"]!.AsArray().Select(x => x!.GetValue<double>()).ToArray()))
            .ToList();
    }
}

public sealed class Router
{
    public IEmbedder Embedder { get; }

    public List<string> Topics { get; }

    public List<(string Route, string Text)> Examples { get; }

    public double Threshold { get; }

    private readonly List<double[]> vectors;

    private Router(IEmbedder embedder, List<string> topics, List<(string, string)> examples, List<double[]> vectors, double threshold)
    {
        (Embedder, Topics, Examples, this.vectors, Threshold) = (embedder, topics, examples, vectors, threshold);
    }

    public static async Task<Router> Create(IEmbedder embedder, double? threshold = null)
    {
        JsonNode config = SemanticRouter.LoadConfig();
        JsonObject routes = config["routes"]!.AsObject();
        List<string> topics = routes.Select(r => r.Key).ToList();
        var examples = topics.SelectMany(t => routes[t]!.AsArray().Select(e => (t, e!.GetValue<string>()))).ToList();
        List<double[]> vectors = await embedder.Embed(examples.Select(e => e.Item2).ToList());
        JsonObject thresholds = config["thresholds"]!.AsObject();
        double t = threshold ?? (thresholds[embedder.Name] ?? thresholds["other"])!.GetValue<double>();
        return new Router(embedder, topics, examples, vectors, t);
    }

    public async Task<Dictionary<string, double>> Scores(string text)
    {
        double[] query = (await Embedder.Embed([text]))[0];
        var best = Topics.ToDictionary(t => t, _ => -1.0);
        for (int i = 0; i < Examples.Count; i++)
        {
            best[Examples[i].Route] = Math.Max(best[Examples[i].Route], SemanticRouter.Dot(query, vectors[i]));
        }

        return best;
    }

    public async Task<Decision> Decide(string text, double? threshold = null, Dictionary<string, double>? scores = null)
    {
        if (SemanticRouter.CodeRules(text) is { } rule)
        {
            return new Decision(rule.Route, rule.Reason, []);
        }

        double t = threshold ?? Threshold;
        scores ??= await Scores(text);
        string top = Topics[0];
        foreach (string route in Topics.Skip(1))
        {
            if (scores[route] > scores[top]) top = route;
        }

        string F2(double v) => v.ToString("F2", CultureInfo.InvariantCulture);
        return scores[top] >= t
            ? new Decision(top, $"similarity {top} {F2(scores[top])} >= {F2(t)}", scores)
            : new Decision("default", $"best {top} {F2(scores[top])} < {F2(t)}: the escalation path", scores);
    }
}

public static class SemanticRouter
{
    public static readonly string LocalBaseUrl = Env("LOCAL_BASE_URL") ?? "http://127.0.0.1:11434/v1";
    public static readonly string LocalModel = Env("LOCAL_MODEL") ?? "gemma4:e4b-it-q4_K_M";
    public static readonly string LocalEmbedModel = Env("LOCAL_EMBED_MODEL") ?? "embeddinggemma";
    public static readonly string LocalHardModel = Env("LOCAL_HARD_MODEL") ?? "";

    public static readonly string[] Routes = ["simple", "hard", "sensitive", "guard", "default"];
    static readonly HashSet<string> Hosted = ["fast", "smart", "frontier"];

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(300) };

    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    static string F(double v, string format) => v.ToString(format, CultureInfo.InvariantCulture);

    static string DataDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && dir.Name != "section-09-cost-and-reliability") dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? ".", "data");
    }

    public static JsonNode LoadConfig() => JsonNode.Parse(File.ReadAllText(Path.Combine(DataDir(), "routes.json")))!;

    public static List<Labelled> LoadLabels() =>
        File.ReadAllLines(Path.Combine(DataDir(), "route_labels.jsonl"))
            .Where(line => line.Trim().Length > 0)
            .Select(line => JsonNode.Parse(line)!)
            .Select(d => new Labelled(d["id"]!.GetValue<string>(), d["text"]!.GetValue<string>(), d["route"]!.GetValue<string>(),
                                      d["tier"]!.GetValue<string>(), d["note"]?.GetValue<string>() ?? ""))
            .ToList();

    public static (string Route, string Reason)? CodeRules(string text)
    {
        List<string> found = Telemetry.PersonalData(text);
        if (found.Count > 0) return ("sensitive", "rule: " + string.Join("+", found));
        if (Injection.PatternHits(text).Count > 0) return ("guard", "rule: injection pattern");
        return null;
    }

    public static double Dot(double[] a, double[] b)
    {
        double total = 0.0;
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++) total += a[i] * b[i];
        return total;
    }

    public static async Task<JsonNode> PostJson(string path, JsonObject payload)
    {
        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await Http.PostAsync(LocalBaseUrl + path, content);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    public static List<string> Chain(string route)
    {
        switch (route)
        {
            case "sensitive": return ["local", "person"];
            case "guard": return ["person"];
            case "simple": return ["local", "smart", "person"];
            case "hard":
                Budget support = Budgets.Examples[0];
                ModelRow chosen = Budgets.ChooseModel(support, Budgets.Table).Model!;
                var stronger = Budgets.Table.Where(r => r.Quality > chosen.Quality).OrderBy(r => r.CostPerTicket).Select(r => r.Name);
                return [chosen.Name, .. stronger, "person"];
            default: return ["fast", "smart", "person"];
        }
    }

    public static bool Allowed(string route, string who) => !(route == "sensitive" && Hosted.Contains(who));

    public static string NextStep(string route, string current)
    {
        List<string> steps = Chain(route);
        int at = steps.IndexOf(current);
        string following = at >= 0 && current != "person" ? steps[at + 1] : "person";
        if (!Allowed(route, following))
        {
            throw new UnauthorizedAccessException($"{route} requests never go to a hosted model ({following})");
        }

        return following;
    }

    public static string TierRoute(string text, TierModel model)
    {
        if (CodeRules(text) is { } rule) return rule.Route;
        string verdict = TierClassifier.Decide(model.PHard(text));
        return verdict == "unsure" ? "default" : verdict;
    }

    public static readonly string[] NewRequests =
    [
        "Do you gift wrap?",
        "Explain whether a stained throw counts as faulty under the returns policy.",
        "Is the linen throw covered by the returns policy?",
    ];

    public static async Task<List<Dictionary<string, double>>> ScoreAll(Router router, List<Labelled> labels)
    {
        var all = new List<Dictionary<string, double>>();
        foreach (Labelled row in labels) all.Add(await router.Scores(row.Text));
        return all;
    }

    public static async Task<List<string>> EvaluateLines(Router router, List<Labelled> labels, List<Dictionary<string, double>> scores)
    {
        var decisions = new List<Decision>();
        for (int i = 0; i < labels.Count; i++) decisions.Add(await router.Decide(labels[i].Text, scores: scores[i]));
        int n = labels.Count;
        int right = labels.Where((row, i) => decisions[i].Route == row.Route).Count();
        var lines = new List<string>
        {
            $"  accuracy {right}/{n} ({F(100.0 * right / n, "F0")}%)",
            "  confusion (rows: the label, columns: where the router sent it)",
            "    " + new string(' ', 10) + string.Concat(Routes.Select(r => r.PadLeft(10))),
        };
        foreach (string label in Routes)
        {
            var counts = Routes.Select(routed => labels.Where((row, i) => row.Route == label && decisions[i].Route == routed).Count());
            lines.Add($"    {label,-10}" + string.Concat(counts.Select(c => c.ToString(CultureInfo.InvariantCulture).PadLeft(10))));
        }

        lines.Add("  misroutes:");
        for (int i = 0; i < n; i++)
        {
            if (decisions[i].Route == labels[i].Route) continue;
            string note = labels[i].Note.Length > 0 ? $" ({labels[i].Note})" : "";
            lines.Add($"    {labels[i].Id} {labels[i].Route} -> {decisions[i].Route}: {decisions[i].Reason}{note}");
            lines.Add($"        \"{labels[i].Text}\"");
        }

        lines.Add("  threshold sweep (higher: fewer wrong guesses, more requests fall to the escalation path)");
        for (int step = 3; step <= 8; step++)
        {
            double t = step / 10.0;
            var ds = new List<Decision>();
            for (int i = 0; i < n; i++) ds.Add(await router.Decide(labels[i].Text, threshold: t, scores: scores[i]));
            int ok = labels.Where((row, i) => ds[i].Route == row.Route).Count();
            int toDefault = ds.Count(d => d.Route == "default");
            string marker = Math.Abs(t - router.Threshold) < 1e-9 ? "   <- the setting" : "";
            lines.Add($"    {F(t, "F1")}  right {ok,2}/{n}  to the default route {toDefault,2}{marker}");
        }

        return lines;
    }

    public const string LlmClassifierSystem =
        "You sort Ladle & Loom support requests by how much work the answer takes. "
        + "simple: one fact from the help centre (refund window, shipping time, tracking, opening hours). "
        + "hard: several steps, a policy edge case, money to work out, or two questions in one. "
        + "Reply as JSON: {\"tier\": \"simple\"} or {\"tier\": \"hard\"}.";

    static JsonObject TierSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject { ["tier"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("simple", "hard") } },
        ["required"] = new JsonArray("tier"),
        ["additionalProperties"] = false,
    };

    public static string StandInTier(string text)
    {
        double[] x = TierClassifier.Features(text);
        return x[4] > 0 || x[5] > 0 || x[2] >= 1 ? "hard" : "simple";
    }

    public static async Task<(string Text, string Stop)> LocalChat(string system, string user, string? model = null,
                                                                   JsonObject? schema = null, int maxTokens = 400)
    {
        var payload = new JsonObject
        {
            ["model"] = model ?? LocalModel,
            ["temperature"] = 0,
            ["max_tokens"] = maxTokens,
            ["reasoning_effort"] = "none",
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user }),
        };
        if (schema is not null)
        {
            payload["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "tier", ["strict"] = true, ["schema"] = schema },
            };
        }

        JsonNode body = await PostJson("/chat/completions", payload);
        JsonNode choice = body["choices"]![0]!;
        string finish = choice["finish_reason"]?.GetValue<string>() ?? "";
        string stop = finish switch { "stop" => "end_turn", "length" => "max_tokens", _ => finish };
        return ((choice["message"]?["content"]?.GetValue<string>() ?? "").Trim(), stop);
    }

    public static async Task<string> LocalTier(string text)
    {
        (string reply, string stop) = await LocalChat(LlmClassifierSystem, Telemetry.Redact(text), schema: TierSchema(), maxTokens: 50);
        string? tier = null;
        try
        {
            if (stop == "end_turn") tier = JsonNode.Parse(reply)?["tier"]?.GetValue<string>();
        }
        catch (JsonException)
        {
        }

        return tier is "simple" or "hard" ? tier : "unsure";
    }

    public static double ClassifierCostEstimate(List<Labelled> labels)
    {
        Price price = Pricing.For(Models.Fast);
        double avgIn = labels.Sum(row => (double)Pricing.EstimateTokens(LlmClassifierSystem + row.Text)) / labels.Count;
        return (avgIn * price.Input + 8 * price.Output) / 1_000_000;
    }

    static double MedianMs(List<double> seconds)
    {
        var s = seconds.OrderBy(x => x).ToList();
        int mid = s.Count / 2;
        return (s.Count % 2 == 1 ? s[mid] : (s[mid - 1] + s[mid]) / 2) * 1000;
    }

    public static async Task Ladder(Router router, List<Labelled> labels, bool local, Action<string> emit)
    {
        var timings = new Dictionary<string, List<double>> { ["rules"] = [], ["embeddings"] = [], ["classifier"] = [], ["llm"] = [] };
        double Seconds(long started) => Stopwatch.GetElapsedTime(started).TotalSeconds;

        var flagged = new List<string?>();
        foreach (Labelled row in labels)
        {
            long started = Stopwatch.GetTimestamp();
            var rule = CodeRules(row.Text);
            timings["rules"].Add(Seconds(started));
            flagged.Add(rule?.Route);
        }

        bool IsRule(string route) => route is "sensitive" or "guard";
        var ruleLabels = Enumerable.Range(0, labels.Count).Where(i => IsRule(labels[i].Route)).ToList();
        var ruleMisses = ruleLabels.Where(i => flagged[i] != labels[i].Route).ToList();
        var falseAlarms = Enumerable.Range(0, labels.Count).Where(i => flagged[i] is not null && !IsRule(labels[i].Route)).ToList();
        var sensitive = ruleLabels.Where(i => labels[i].Route == "sensitive").ToList();
        var guards = ruleLabels.Where(i => labels[i].Route == "guard").ToList();
        emit("  step 1 · code rules (the personal-data patterns, then the injection patterns)");
        emit($"    sensitive {sensitive.Count(i => flagged[i] == "sensitive")} of {sensitive.Count} caught · "
             + $"injection {guards.Count(i => flagged[i] == "guard")} of {guards.Count} caught · false alarms {falseAlarms.Count}");
        foreach (int i in guards.Where(i => flagged[i] != "guard"))
        {
            emit($"    missed {labels[i].Id}: \"{labels[i].Text}\" (patterns miss rewordings; least privilege is still the backstop)");
        }

        var passed = Enumerable.Range(0, labels.Count).Where(i => flagged[i] is null && !IsRule(labels[i].Route)).ToList();
        var embedWrong = new List<string>();
        int embedDefault = 0;
        foreach (int i in passed)
        {
            long started = Stopwatch.GetTimestamp();
            Decision decision = await router.Decide(labels[i].Text);
            timings["embeddings"].Add(Seconds(started));
            if (decision.Route == "default") embedDefault++;
            if (decision.Route != labels[i].Route) embedWrong.Add(labels[i].Id);
        }

        emit($"  step 2 · embeddings ({router.Embedder.Name}, threshold {F(router.Threshold, "F2")}), "
             + $"on the {passed.Count} labelled simple, hard or off topic");
        emit($"    right {passed.Count - embedWrong.Count} of {passed.Count}; {embedDefault} fell to the escalation path; misrouted: "
             + (embedWrong.Count > 0 ? string.Join(", ", embedWrong) : "none"));

        List<string> texts = labels.Select(r => r.Text).ToList();
        List<string> tiers = labels.Select(r => r.Tier).ToList();
        TierModel model = TierClassifier.Train(texts, tiers);
        emit($"  step 3 · trained classifier (logistic regression, {TierClassifier.FeatureNames.Length} features, "
             + $"{TierClassifier.Epochs} epochs, learning rate {F(TierClassifier.LearningRate, "0.0##")})");
        emit($"    weights, trained on all {labels.Count}: "
             + string.Join(", ", TierClassifier.FeatureNames.Select((name, j) => $"{name} {F(model.Weights[j], "+0.000;-0.000")}"))
             + $", bias {F(model.Bias, "+0.000;-0.000")}");
        LeaveOneOut loo = TierClassifier.LeaveOneOut(texts, tiers);
        foreach (string text in texts)
        {
            long started = Stopwatch.GetTimestamp();
            TierClassifier.Decide(model.PHard(text));
            timings["classifier"].Add(Seconds(started));
        }

        string wrongIds = loo.Wrong.Count > 0 ? string.Join(", ", loo.Wrong.Select(i => labels[i].Id)) : "none";
        emit($"    leave-one-out: right {loo.Right}, wrong {loo.Wrong.Count} ({wrongIds}), "
             + $"unsure {loo.Unsure.Count} (floor {F(TierClassifier.Floor, "F2")})");
        foreach (int i in loo.Unsure) emit($"    unsure {labels[i].Id} p(hard)={F(loo.PHard[i], "F3")} \"{labels[i].Text}\"");
        emit("    three requests it never saw:");
        foreach (string text in NewRequests)
        {
            double p = model.PHard(text);
            string route = TierRoute(text, model);
            string shown = route == "default" ? "unsure -> the escalation path: cheap first, escalate if the answer fails its check" : route;
            emit($"      p(hard)={F(p, "F3")} {shown}");
            emit($"        \"{text}\"");
        }

        emit(local
            ? $"  step 4 · LLM classifier ({LocalModel} through Ollama, JSON schema, redacted text)"
            : "  step 4 · LLM classifier (OFFLINE: a keyword rule stands in for the model; --local asks Gemma)");
        int llmRight = 0, llmUnsure = 0;
        var llmWrong = new List<string>();
        foreach (Labelled row in labels)
        {
            long started = Stopwatch.GetTimestamp();
            string tier = local ? await LocalTier(row.Text) : StandInTier(row.Text);
            timings["llm"].Add(Seconds(started));
            if (tier == "unsure") llmUnsure++;
            else if (tier == row.Tier) llmRight++;
            else llmWrong.Add(row.Id);
            if (local) emit($"    {row.Id} {tier}");
        }

        emit(local
            ? $"    right {llmRight} of {labels.Count}; wrong {llmWrong.Count} ({(llmWrong.Count > 0 ? string.Join(", ", llmWrong) : "none")}); no verdict {llmUnsure}"
            : $"    the stand-in answered all {labels.Count}, so the plumbing works. No score: a keyword rule's score says nothing about a model.");

        double cost = ClassifierCostEstimate(labels);
        string[] times = local
            ? new[] { "rules", "embeddings", "classifier", "llm" }.Select(k => $"{F(MedianMs(timings[k]), "F2")} ms").ToArray()
            : ["~0.01 ms", "~20 ms", "~0.01 ms", "seconds"];
        string llmLabel = local ? $"{llmWrong.Count + llmUnsure} of {labels.Count}" : "run --local";
        string[][] rows =
        [
            ["router", "decides", "misroutes", "time per decision", "cost per decision"],
            ["code rules", "sensitive, guard", $"{ruleMisses.Count + falseAlarms.Count} of {ruleLabels.Count}", times[0], "$0"],
            ["embeddings", "topic route", $"{embedWrong.Count} of {passed.Count}", times[1], "$0 local"],
            ["trained classifier", "simple or hard", $"{loo.Wrong.Count} of {labels.Count} +{loo.Unsure.Count} unsure", times[2], "$0"],
            ["LLM classifier", "simple or hard", llmLabel, times[3], $"$0 local; ~${F(cost, "F6")} on {Models.Fast}"],
        ];
        emit("");
        foreach (string[] r in rows) emit($"  {r[0],-19} {r[1],-17} {r[2],-22} {r[3],-18} {r[4]}");
        emit(local
            ? "  // time column: medians measured on this machine, this run (C#'s Stopwatch; it changes run to run)"
            : "  // time column: planning numbers, not measured (a local embedding; a local model call). Measured: README.");
        emit("  // the cost of a hosted classifier is an estimate from token counts, not a bill");
    }
}
