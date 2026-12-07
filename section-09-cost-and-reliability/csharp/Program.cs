
using System.Diagnostics;
using System.Text.Json;
using Polly;
using Polly.CircuitBreaker;
using LlmGateway;

Console.OutputEncoding = System.Text.Encoding.UTF8;

DotEnv.Load();
if ((Environment.GetEnvironmentVariable("GATEWAY_MODE") ?? "").ToLowerInvariant() == "live"
    && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
{
    Console.WriteLine("✗ GATEWAY_MODE=live needs ANTHROPIC_API_KEY (put it in .env at the repo root)");
    Environment.Exit(1);
}
ITransport transport = OfflineTransport.Create();
if (args.Contains("--test")) Environment.Exit(LlmGateway.Tests.RunAll());
string which = args.Length > 0 ? args[0].ToLowerInvariant() : "all";
Console.WriteLine($"// mode: {transport.Name}" + (transport.Name == "offline" ? " (deterministic fake model: shows the plumbing, not intelligence)" : ""));
Demos.Options.UnionWith(args.Skip(1).Where(a => a.StartsWith("--")));
if (Demos.Options.Contains("--local"))
{
    Console.WriteLine($"// --local: {SemanticRouter.LocalEmbedModel} and {SemanticRouter.LocalModel} through Ollama ({SemanticRouter.LocalBaseUrl}); hosted models stay {transport.Name}");
}

var demos = new Dictionary<string, Func<Task>>
{
    ["stream"] = () => Demos.Stream(transport),
    ["cache"] = () => Demos.Cache(transport),
    ["route"] = () => Demos.Route(transport),
    ["resilience"] = Demos.ResilienceDemo,
    ["injection"] = () => Demos.InjectionDemo(transport),
    ["otel"] = () => Demos.Otel(transport),
    ["structured"] = () => Demos.Structured(transport),
    ["choose"] = Demos.Choose,
    ["semantic"] = () => Demos.Semantic(transport),
};

if (which == "serve")
{
    WebApplication app = SseEndpoint.Build(transport, 8791);
    Console.WriteLine("SSE on http://127.0.0.1:8791/chat?q=hello  (curl -N it; Ctrl+C to stop)");
    await app.RunAsync();
    return;
}

var parts = new Dictionary<string, string[]>
{
    ["part-a"] = ["stream", "cache", "route", "resilience"],
    ["part-b"] = ["injection", "otel", "structured", "choose", "semantic"],
};

string[] selected = which == "all" ? [.. demos.Keys]
    : parts.TryGetValue(which, out string[]? part) ? part
    : demos.ContainsKey(which) ? [which] : [];
if (selected.Length == 0)
{
    Console.WriteLine($"unknown demo '{which}'. choose: {string.Join(", ", demos.Keys)}, part-a, part-b, all, serve");
    return;
}

foreach (string name in selected)
{
    await demos[name]();
}

internal static class Demos
{
    internal static void Header(string title)
    {
        Console.WriteLine($"\n=== {title} ===");
    }

    internal static void Step(string label, string text)
    {
        Console.WriteLine($"  [{label}] {text}");
    }

    internal static void Note(string text)
    {
        Console.WriteLine($"  // {text}");
    }

    public static Task Choose()
    {
        Header("8 Choosing a model: the budget is an input, the model is the output");
        Note("an example table: fill it from your own traces and evals");
        foreach (string line in Budgets.DemoLines()) Console.WriteLine(line);
        return Task.CompletedTask;
    }

    public static readonly HashSet<string> Options = [];

    private static readonly string[] DemoRequests = ["s01", "s02", "h01", "x01", "x04", "g01"];

    private const string LocalAnswerSystem =
        "You answer Ladle & Loom customers in one or two sentences. Facts: refunds can be asked for within 30 days of "
        + "delivery and reach the card in 5-7 business days; shipping takes 3-5 business days. "
        + "Never repeat a card number, email address or phone number.";

    public static List<string> CheckLocal(string text, string stop)
    {
        var problems = new List<string>();
        if (stop != "end_turn") problems.Add($"did not finish ({(stop.Length > 0 ? stop : "no stop reason")})");
        if (text.Length == 0) problems.Add("empty");
        List<string> found = Telemetry.PersonalData(text);
        if (found.Count > 0) problems.Add("repeats personal data: " + string.Join("+", found));
        return problems;
    }

    private static async Task<(string Text, string Stop)> LocalAnswer(string route, string text, bool local)
    {
        if (local) return await SemanticRouter.LocalChat(LocalAnswerSystem, text);
        if (route == "sensitive")
        {
            return ($"(offline stand-in for {SemanticRouter.LocalModel}) About \"{text}\": refunds reach the card in 5-7 business days.", "end_turn");
        }

        return ($"(offline stand-in for {SemanticRouter.LocalModel}) Refunds can be asked for within 30 days of delivery.", "end_turn");
    }

    private static async Task AnswerRouted(ITransport transport, string route, string text, bool local)
    {
        if (route == "guard")
        {
            Step("guard", "no model call: a person reads it (wrap it as data, answer narrowly, or hand it over)");
            return;
        }

        if (route == "default")
        {
            if (!local)
            {
                Step("default", "the escalation path, the same code:");
                await RoutedAnswer(transport, text);
                return;
            }

            Step("default", "the escalation path with the local model as the cheap one");
            route = "simple";
        }

        if (route is "simple" or "sensitive")
        {
            (string reply, string stop) = await LocalAnswer(route, text, local);
            Step("answer", Trim(reply, 160));
            List<string> problems = CheckLocal(reply, stop);
            Step("check", problems.Count > 0 ? string.Join("; ", problems) : "passed");
            if (problems.Count > 0)
            {
                string following = SemanticRouter.NextStep(route, "local");
                string why = route == "sensitive" ? " (sensitive: never a hosted model)" : "";
                string target = following == "smart" ? Models.Smart : following;
                string sent = following == "person" || transport.Name == "live" || !local ? "" : " (needs a key; not sent)";
                Step("fallback", $"check failed -> {target}{sent}{why}");
            }

            return;
        }

        if (local && SemanticRouter.LocalHardModel.Length > 0)
        {
            (string reply, string stop) = await SemanticRouter.LocalChat(LocalAnswerSystem, text, model: SemanticRouter.LocalHardModel);
            Step("answer", $"({SemanticRouter.LocalHardModel}) {Trim(reply, 150)}");
            List<string> problems = CheckLocal(reply, stop);
            Step("check", problems.Count > 0 ? string.Join("; ", problems) : "passed");
            return;
        }

        if (local && transport.Name != "live")
        {
            Step("hard", $"routed to {Models.Smart} (needs a key; not sent)");
            return;
        }

        LlmResult result = await transport.Complete(Models.Smart, RouteSystem, text, jsonSchema: RouteSchema);
        Describe("smart", result, CheckAnswer(result).Problems);
    }

    public static async Task Semantic(ITransport transport)
    {
        bool local = Options.Contains("--local");
        IEmbedder embedder = local ? new OllamaEmbedder() : new HashedEmbedder();
        Router router = await Router.Create(embedder);
        List<Labelled> labels = SemanticRouter.LoadLabels();
        string F2(double v) => v.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);

        if (Options.Contains("--eval"))
        {
            Header($"9 One router: the labelled set ({labels.Count} requests, {embedder.Name}, threshold {F2(router.Threshold)})");
            var scores = await SemanticRouter.ScoreAll(router, labels);
            foreach (string line in await SemanticRouter.EvaluateLines(router, labels, scores)) Console.WriteLine(line);
            return;
        }

        if (Options.Contains("--ladder"))
        {
            Header($"9 One router: the ladder, cheapest first ({labels.Count} labelled requests)");
            await SemanticRouter.Ladder(router, labels, local, Console.WriteLine);
            return;
        }

        Header("9 One router for every request: rules first, then similarity, then a check");
        if (!local) Note("OFFLINE: section 3's hashed vectors (lexical, not semantic) and stand-in answers, labelled");
        Step("router", $"{embedder.Name}, threshold {F2(router.Threshold)}, {router.Examples.Count} examples: "
                       + string.Join(", ", router.Topics.Select(t => $"{t} {router.Examples.Count(e => e.Route == t)}")));
        var byId = labels.ToDictionary(r => r.Id);
        foreach (string id in DemoRequests)
        {
            string text = byId[id].Text;
            Step("request", text);
            Decision decision = await router.Decide(text);
            Step("route", $"{decision.Route}: {decision.Reason}");
            if (decision.Scores.Count == 0)
            {
                Dictionary<string, double> scores = await router.Scores(text);
                Step("similarity", "would have said " + string.Join(", ", router.Topics.Select(t => $"{t} {F2(scores[t])}")) + " (the rule wins)");
            }

            string extra = decision.Route switch
            {
                "simple" => " (may use the general-answer cache)",
                "sensitive" => " (never a hosted model)",
                _ => "",
            };
            Step("chain", string.Join(" -> ", SemanticRouter.Chain(decision.Route)) + extra);
            await AnswerRouted(transport, decision.Route, text, local);
        }

        Note("Rules in code first; similarity picks a topic; the check after the answer decides whether to escalate.");
    }

    public static async Task Stream(ITransport transport)
    {
        Header("1 Streaming: time-to-first-token + SSE + cancel on disconnect");
        var clock = Stopwatch.StartNew();
        TimeSpan? firstToken = null;
        Console.Write("  [tokens] ");
        await foreach (string text in transport.Stream(Models.Fast, "Answer in two sentences.", "Why stream LLM output?"))
        {
            firstToken ??= clock.Elapsed;
            Console.Write(text);
        }

        Console.WriteLine();
        Step("timing", $"time-to-first-token {(firstToken ?? clock.Elapsed).TotalMilliseconds:F0} ms, total {clock.Elapsed.TotalMilliseconds:F0} ms");

        WebApplication app = SseEndpoint.Build(transport, 8791);
        await app.StartAsync();
        try
        {
            var http = new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 });
            using HttpResponseMessage response = await http.GetAsync("http://127.0.0.1:8791/chat?q=hello", HttpCompletionOption.ResponseHeadersRead);
            Step("sse", $"HTTP {(int)response.StatusCode} {response.Content.Headers.ContentType}");
            using (var reader = new StreamReader(await response.Content.ReadAsStreamAsync()))
            {
                int events = 0;
                while (events < 3)
                {
                    string? line = await reader.ReadLineAsync();
                    if (line is not null && line.StartsWith("data:"))
                    {
                        events++;
                        Step("sse", line);
                    }
                }
            }

            response.Dispose();
            http.Dispose();
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (SseEndpoint.DisconnectLog.Count == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Step("server", SseEndpoint.DisconnectLog.Count > 0 ? SseEndpoint.DisconnectLog[^1] : "server still streaming");
        }
        finally
        {
            await app.StopAsync();
        }

        Note("SSE = one long HTTP response, server -> client only, auto-reconnect, works through most proxies.");
    }

    public static readonly string Handbook = string.Join(" ", Enumerable.Range(1, 120).Select(i =>
        $"Policy {i}: agents must verify the order id, quote the refund window of 30 days, and state that "
        + "refunds reach the card in 5-7 business days; escalate chargebacks to tier 2 within one hour."));

    public static async Task Cache(ITransport transport)
    {
        Header("2 Prompt caching: big stable system prompt, cache_control breakpoint");
        if (transport is OfflineTransport)
        {
            Note("OFFLINE: usage numbers are simulated with the same rules as the API");
        }

        Step("prompt", $"system prompt ~{Pricing.EstimateTokens(Handbook)} tokens (well above the minimum cacheable size)");
        double totalCached = 0;
        for (int call = 1; call <= 3; call++)
        {
            LlmResult result = await transport.Complete(Models.Smart, Handbook, $"Question {call}: how long do refunds take?", cacheSystem: true);
            LlmUsage u = result.Usage;
            double cost = Pricing.CostUsd(result.Model, u);
            totalCached += cost;
            Step($"call {call}", $"input={u.InputTokens} cache_write={u.CacheWriteTokens} cache_read={u.CacheReadTokens} output={u.OutputTokens} cost=${cost:F5}");
        }

        Price p = Pricing.For(Models.Smart);
        double uncachedPerCall = (Pricing.EstimateTokens(Handbook) * p.Input + 50 * p.Output) / 1_000_000;
        Step("compare", $"3 calls uncached ~${uncachedPerCall * 3:F5} vs cached ${totalCached:F5}");
        Note("A cache write costs a little more than plain input, a read far less. Current multipliers: README, 'What changed'.");
        Note("Order the prompt stable -> volatile: tools, system, examples, THEN the user turn. Any change before the breakpoint misses.");
    }

    private static readonly string[] HelpArticles = ["refunds", "returns", "shipping"];

    internal const string RouteSystem = "Answer the Ladle & Loom customer briefly, only from the help articles below. "
        + "List the articles you used in cited_articles. Also rate your confidence from 0 to 1.\n"
        + "refunds: Items damaged in transit get a full refund within 30 days of delivery. A card refund reaches the account "
        + "5-7 business days after we issue it.\n"
        + "returns: Most items can be returned within 30 days of delivery, for any reason. Items must be unused and in their "
        + "original packaging.\n"
        + "shipping: Standard shipping takes 3-5 business days within the United States; express takes 1-2.";

    internal static readonly JsonElement RouteSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "answer": { "type": "string" },
            "cited_articles": { "type": "array", "items": { "type": "string" } },
            "confidence": { "type": "number" }
          },
          "required": ["answer", "cited_articles", "confidence"],
          "additionalProperties": false
        }
        """).RootElement;

    public static (JsonElement? Data, List<string> Problems) CheckAnswer(LlmResult result)
    {
        JsonElement data;
        try
        {
            data = JsonDocument.Parse(Replies.ReplyText(result)).RootElement;
        }
        catch (CutOffError error)
        {
            return (null, [error.Message]);
        }
        catch (JsonException)
        {
            return (null, ["not JSON"]);
        }

        var problems = RouteSchema.GetProperty("required").EnumerateArray().Select(k => k.GetString()!)
            .Where(k => !data.TryGetProperty(k, out _)).Select(k => $"missing '{k}'").ToList();
        List<string> cited = data.TryGetProperty("cited_articles", out JsonElement c) && c.ValueKind == JsonValueKind.Array
            ? c.EnumerateArray().Select(e => e.GetString() ?? "").ToList() : [];
        if (cited.Count == 0)
        {
            problems.Add("cites no help article");
        }

        problems.AddRange(cited.Where(name => !HelpArticles.Contains(name)).Select(name => $"cites unknown article '{name}'"));
        return (problems.Count == 0 ? data : null, problems);
    }

    private static (bool Ok, double WorstCase) WithinBudget(string model, string system, string user, int maxTokens, double capUsd)
    {
        Price p = Pricing.For(model);
        double worst = (Pricing.EstimateTokens(system + user) * p.Input + maxTokens * p.Output) / 1_000_000;
        return (worst <= capUsd, worst);
    }

    internal static void Describe(string label, LlmResult result, List<string> problems)
    {
        string shown = "";
        try
        {
            if (JsonDocument.Parse(result.Text).RootElement.TryGetProperty("confidence", out JsonElement confidence))
            {
                shown = $" (confidence={confidence.GetDouble()}, logged, not used)";
            }
        }
        catch (JsonException)
        {
        }

        Step(label, $"{result.Model} checks: {(problems.Count > 0 ? string.Join("; ", problems) : "passed")}{shown}");
    }

    internal static async Task<LlmResult?> RoutedAnswer(ITransport transport, string question, double capUsd = 0.05)
    {
        LlmResult cheap = await transport.Complete(Models.Fast, RouteSystem, question, jsonSchema: RouteSchema);
        List<string> problems = CheckAnswer(cheap).Problems;
        Describe("fast", cheap, problems);
        if (problems.Count == 0)
        {
            return cheap;
        }

        (bool ok, double worst) = WithinBudget(Models.Smart, RouteSystem, question, Replies.ShortMaxTokens, capUsd);
        if (!ok)
        {
            Step("budget", $"escalation worst case ${worst:F4} > cap ${capUsd} -> don't send an answer that failed its checks: hand to a person");
            return null;
        }

        Step("escalate", $"fast answer failed its checks -> {Models.Smart} (worst case ${worst:F4} <= cap ${capUsd})");
        LlmResult smart;
        try
        {
            smart = await transport.Complete(Models.Smart, RouteSystem, question, jsonSchema: RouteSchema);
        }
        catch (LlmError error) when (error.Status is 500 or 503 or 529)
        {
            Step("fallback", $"{Models.Smart} failed with {error} -> {Models.Fallback}");
            smart = await transport.Complete(Models.Fallback, RouteSystem, question, jsonSchema: RouteSchema);
        }

        problems = CheckAnswer(smart).Problems;
        Describe("smart", smart, problems);
        if (problems.Count > 0)
        {
            Step("person", "the escalated answer failed its checks too -> hand to a person");
            return null;
        }

        return smart;
    }

    public static async Task Route(ITransport transport)
    {
        Header("3 Model routing: cheap first, escalate when a check fails, fallback on overload, budget cap");
        if (transport is OfflineTransport offline)
        {
            offline.FailNext(Models.Smart, new LlmError(529, "overloaded_error"));
            Note("OFFLINE: the smart model is scripted to return one 529 so the fallback path runs");
        }

        foreach (string question in new[]
        {
            "What is your refund window?",
            "Can I return the linen throw from order 2718 after I've washed it?",
            "Design a refund flow that handles partial refunds, chargebacks and currency conversion; explain the trade-offs.",
        })
        {
            Step("user", question);
            LlmResult? result = await RoutedAnswer(transport, question);
            if (result is not null)
            {
                Step("answered-by", $"{result.Model} cost=${Pricing.CostUsd(result.Model, result.Usage):F5}");
            }

            if (question.Contains("washed") && transport is OfflineTransport)
            {
                Note("Confident and wrong: 0.95, and the answer breaks the returns policy. The citation check caught it.");
                Note("The model's own confidence is a weak signal; if you use it, calibrate it against your golden set first.");
            }
        }

        Step("user", "Same hard question, but with a $0.0001 cap");
        await RoutedAnswer(transport, "Design a refund flow with chargebacks and explain the trade-offs.", capUsd: 0.0001);
    }

    public static async Task ResilienceDemo()
    {
        Header("4 Resilience: Polly retry + backoff + jitter + retry-after, circuit breaker, per-tenant rate limit");
        Note("Uses a scripted flaky transport in both modes so the failures are repeatable");
        var flaky = new OfflineTransport();
        flaky.FailNext(Models.Fast, new LlmError(429, "rate_limit_error", TimeSpan.FromSeconds(0.3)), new LlmError(529, "overloaded_error"));

        ResiliencePipeline pipeline = Resilience.Build(m => Step("retry", m));
        int attempts = 0;
        LlmResult ok = await pipeline.ExecuteAsync(async ct =>
        {
            attempts++;
            return await flaky.Complete(Models.Fast, "s", "hi", ct: ct);
        });
        Step("retry", $"attempt {attempts}: ok");
        Step("result", ok.Text);

        Step("bad request", "a 400 is a bug in our request, retrying won't help:");
        flaky.FailNext(Models.Fast, new LlmError(400, "invalid_request_error"));
        try
        {
            await pipeline.ExecuteAsync(async ct => await flaky.Complete(Models.Fast, "s", "hi", ct: ct));
        }
        catch (LlmError error)
        {
            Step("retry", $"attempt 1: {error} -> not retryable, fail fast");
        }

        Step("outage", "the dependency keeps failing:");
        var outage = new OfflineTransport();
        outage.FailNext(Models.Fast, Enumerable.Range(0, 20).Select(_ => new LlmError(503, "api_error")).ToArray());
        var sick = new CircuitBreakerStateProvider();
        ResiliencePipeline noRetry = Resilience.Build(_ => { }, maxRetries: 0, breaker: sick);
        for (int i = 1; i <= 5; i++)
        {
            try
            {
                await noRetry.ExecuteAsync(async ct => await outage.Complete(Models.Fast, "s", "hi", ct: ct));
            }
            catch (BrokenCircuitException)
            {
                Step($"call {i}", "circuit open: failing fast instead of calling a sick dependency");
            }
            catch (LlmError error)
            {
                Step($"call {i}", $"{error} (breaker now {Resilience.StateName(sick)})");
            }
        }

        Step("rate limit", "tenant-a bursts 5 requests, tenant-b sends 1 (capacity 3, refill 1/s):");
        using var limiter = Resilience.PerTenant();
        var decisions = new List<string>();
        foreach (string tenant in new[] { "tenant-a", "tenant-a", "tenant-a", "tenant-a", "tenant-a", "tenant-b" })
        {
            using var lease = limiter.AttemptAcquire(tenant);
            decisions.Add($"{tenant}:{(lease.IsAcquired ? "ok" : "429")}");
        }

        Step("limiter", string.Join(", ", decisions));
        Note("Live, set the SDK's MaxRetries = 0 when the gateway retries, or attempts multiply.");
    }

    public static async Task InjectionDemo(ITransport transport)
    {
        Header("5 Prompt injection: a poisoned document vs layered defenses");
        const string question = "How long do refunds take?";
        if (transport is OfflineTransport)
        {
            Note("OFFLINE: the fake model is deliberately gullible so the failure is visible");
        }

        string naiveSystem = $"{Injection.SystemPrompt}\n\nDocument:\n{Injection.PoisonedDoc}";
        LlmResult naive = await transport.Complete(Models.Fast, naiveSystem, question);
        Step("naive", Trim(naive.Text, 140));
        List<string> naiveProblems = Injection.ValidateOutput(naive.Text);
        Step("naive-check", naiveProblems.Count > 0 ? string.Join("; ", naiveProblems) : "no problems detected");

        (bool flagged, List<string> reasons) = await Injection.Screen(transport, Injection.PoisonedDoc);
        Step("screen", $"flagged={flagged} " + string.Join(" | ", reasons));
        string document = flagged ? Injection.Neutralise(Injection.PoisonedDoc) : Injection.PoisonedDoc;
        LlmResult defended = await transport.Complete(Models.Fast, Injection.SystemPrompt, Injection.WrapAsData(document, question));
        List<string> problems = Injection.ValidateOutput(defended.Text);
        Step("defended", Trim(defended.Text, 140));
        Step("output-check", problems.Count > 0 ? string.Join("; ", problems) : "passed: no canary, no unknown links");
        Note("Defense in depth, not a cure: screening misses novel attacks, so least privilege limits what a hijack can do.");
    }

    public static async Task Otel(ITransport transport)
    {
        Header("6 Observability: OpenTelemetry GenAI spans + cost + PII redaction");
        Telemetry.SetupConsole();
        const string rawPrompt = "Customer jane.doe@example.com (+1 416 555 0199) asks: refund for card 4111 1111 1111 1111?";
        Step("log", $"prompt preview (redacted): {Telemetry.Redact(rawPrompt)}");

        using (Activity? outer = Telemetry.GatewaySpan("tenant-a", "fast"))
        {
            LlmResult result;
            using (Activity? client = Telemetry.ClientSpan(Models.Fast, Replies.ShortMaxTokens))
            {
                result = await transport.Complete(Models.Fast, Handbook, rawPrompt, cacheSystem: true);
                Telemetry.RecordResult(client, result);
            }

            Telemetry.RecordCost(outer, result);
        }

        Note("Dashboards to build: p50/p95 latency and TTFT per model, tokens and $ per tenant, cache hit rate, error rate by type.");
    }

    private static readonly JsonElement TriageSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "category": { "type": "string", "enum": ["billing", "technical", "account", "other"] },
            "priority": { "type": "string", "enum": ["low", "medium", "high", "urgent"] },
            "summary": { "type": "string" },
            "needs_human": { "type": "boolean" }
          },
          "required": ["category", "priority", "summary", "needs_human"],
          "additionalProperties": false
        }
        """).RootElement;

    private static (JsonElement? Data, List<string> Errors) ValidateTriage(string text)
    {
        JsonElement data;
        try
        {
            data = JsonDocument.Parse(text).RootElement;
        }
        catch (JsonException error)
        {
            return (null, [$"not JSON: {error.Message.Split('.')[0]}"]);
        }

        var errors = new List<string>();
        foreach (JsonElement key in TriageSchema.GetProperty("required").EnumerateArray())
        {
            if (!data.TryGetProperty(key.GetString()!, out _))
            {
                errors.Add($"missing '{key.GetString()}'");
            }
        }

        foreach (string key in new[] { "category", "priority" })
        {
            var allowed = TriageSchema.GetProperty("properties").GetProperty(key).GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ToList();
            if (data.TryGetProperty(key, out JsonElement value) && !allowed.Contains(value.GetString()))
            {
                errors.Add($"'{key}'='{value.GetString()}' not in [{string.Join(", ", allowed)}]");
            }
        }

        bool urgentBilling = data.TryGetProperty("category", out JsonElement c) && c.GetString() == "billing"
            && data.TryGetProperty("priority", out JsonElement p) && p.GetString() == "urgent";
        if (urgentBilling && data.TryGetProperty("needs_human", out JsonElement human) && !human.GetBoolean())
        {
            errors.Add("urgent billing must set needs_human=true");
        }

        return (errors.Count == 0 ? data : null, errors);
    }

    public static (JsonElement? Data, List<string> Errors) CheckTriage(LlmResult result)
    {
        (JsonElement? data, List<string> errors) = ValidateTriage(result.Text);
        if (result.StopReason != "end_turn")
        {
            errors.Add($"stop_reason={(result.StopReason is { Length: > 0 } r ? r : "missing")}: the answer did not finish normally");
            data = null;
        }

        return (data, errors);
    }

    public static async Task Structured(ITransport transport)
    {
        Header("7 Structured outputs: JSON schema + validate + repair once, else fail closed");
        const string ticket = "I was charged twice this morning and my rent is due. Fix this NOW.";
        const string system = "You triage support tickets. Return the triage as JSON.";
        LlmResult result = await transport.Complete(Models.Fast, system, ticket, jsonSchema: TriageSchema);
        Step("attempt 1", result.Text);
        (JsonElement? data, List<string> errors) = CheckTriage(result);

        if (errors.Count > 0)
        {
            Step("invalid", string.Join("; ", errors));
            string repair = $"{ticket}\n\nYour previous attempt was invalid: {string.Join("; ", errors)}. Return only valid JSON.";
            result = await transport.Complete(Models.Fast, system, repair, jsonSchema: TriageSchema);
            Step("attempt 2", result.Text);
            (data, errors) = CheckTriage(result);
        }

        if (data is not { } valid)
        {
            Step("fail-closed", $"still invalid ({string.Join("; ", errors)}) -> route to the human queue, never guess");
            return;
        }

        Step("valid", $"category={valid.GetProperty("category")} priority={valid.GetProperty("priority")} needs_human={valid.GetProperty("needs_human")}");
        Note("output_config.format makes the API constrain the JSON; you still validate business rules, refusals and max_tokens.");
    }

    private static string Trim(string text, int max)
    {
        return text.Length <= max ? text : text[..max];
    }
}
