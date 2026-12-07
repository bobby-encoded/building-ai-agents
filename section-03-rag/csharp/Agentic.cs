
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentLoop;

namespace RagCitations;

public static partial class Agentic
{
    public const int MaxSearches = 2;
    const int MaxTurns = 4;
    const int MaxPauses = 3;
    const int TopK = 5;

    public static readonly string AgentRules =
        " Use search_help_articles to find the right articles before you answer. If its grade says the results "
        + "are weak, search once more with the words a help article would use (refund, return, exchange, parcel, "
        + $"delivery, payment). You can search at most {MaxSearches} times per question.";

    public static readonly (string Key, string Name)[] Designs =
        [("once", "always retrieve once"), ("agent", "agent decides"), ("both", "retrieve once, may search again")];

    [GeneratedRegex("<document source=\"([^\"]+)\">\n(.*?)\n</document>", RegexOptions.Singleline)]
    private static partial Regex Document();

    public static (bool Good, string Why) Grade(string query, SearchIndex index, List<(int Doc, double Score)> hits) =>
        index.Grade(query, hits);

    public static string Documents(SearchIndex index, List<(int Doc, double Score)> hits) =>
        "<documents>\n" + string.Join("\n", hits.Select(h =>
            $"<document source=\"{index.Chunks[h.Doc].Source}\">\n{index.Chunks[h.Doc].Text}\n</document>")) + "\n</documents>";

    public sealed class SearchTool(SearchIndex index)
    {
        public int Searches { get; set; }
        public List<(int Doc, double Score)> Seen { get; set; } = [];

        public string Run(JsonObject args)
        {
            if (Searches >= MaxSearches)
                return $"No search: the limit is {MaxSearches} per question. Answer from the articles you already have, "
                       + $"or reply exactly: {Answer.NotFound}";
            Searches++;
            var query = (string)args["query"]!;
            var hits = index.Search(query, TopK).GetAwaiter().GetResult();
            Seen.AddRange(hits.Where(h => Seen.All(s => s.Doc != h.Doc)));
            var (good, why) = Grade(query, index, hits);
            var verdict = good ? $"Grade: good ({why} in the top article)."
                : $"Grade: weak ({why} in the top article). Search again with the words a help article would use, "
                  + $"or reply exactly: {Answer.NotFound}";
            return $"{Documents(index, hits)}\n{verdict}";
        }

        public AgentTool Tool() => new(
            "search_help_articles",
            "Search Ladle & Loom's help articles. Returns the 5 best sections with their sources, and a "
            + "grade saying whether the top one holds the query's key words.",
            [new Field("query", "string", "What to search for, ideally in a help article's words, e.g. 'refund timing card'.")],
            ["query"],
            Run);
    }

    public sealed record Outcome(string Answer, int Searches, int Calls, int TokensIn, HashSet<string> Allowed);

    public static (int Calls, int Prompt) Meter(IChatModel model) => model switch
    {
        ClaudeModel c => (c.Calls, c.Usage.Prompt),
        LocalModel l => (l.Calls, l.Usage.Prompt),
        SearchingStandIn s => (s.Calls, s.Usage.Prompt),
        _ => (0, 0),
    };

    public static async Task<Outcome> AnswerQuestion(IChatModel model, string question, SearchIndex index, string design,
        Action<string>? log = null)
    {
        log ??= _ => { };
        var (calls, tokens) = Meter(model);
        var search = new SearchTool(index);
        string answer;
        if (design == "once")
        {
            var hits = await index.Search(question, TopK);
            (search.Searches, search.Seen) = (1, hits);
            answer = await SearchLoop(model, Answer.SystemPrompt, $"{Documents(index, hits)}\n\nQuestion: {question}", [], log);
        }
        else
        {
            var first = $"Question: {question}";
            if (design == "both")
            {
                first = $"{search.Run(new JsonObject { ["query"] = question })}\n\n{first}";
                log($"  (code)    search_help_articles {new JsonObject { ["query"] = question }.ToJsonString()}");
                log($"← result    {Summary(first)}");
            }

            answer = await SearchLoop(model, Answer.SystemPrompt + AgentRules, first, [search.Tool()], log);
        }

        var (callsAfter, tokensAfter) = Meter(model);
        return new Outcome(answer, search.Searches, callsAfter - calls, tokensAfter - tokens,
            search.Seen.Select(h => index.Chunks[h.Doc].Source).ToHashSet());
    }

    static async Task<string> SearchLoop(IChatModel model, string system, string first, List<AgentTool> tools, Action<string> log)
    {
        var history = new List<Turn> { new("user", Text: first) };
        var byName = tools.ToDictionary(t => t.Name);
        int turns = 0, pauses = 0;
        while (turns < MaxTurns)
        {
            var reply = await model.Create(system, history, tools);
            history.Add(new Turn("assistant", Reply: reply));
            switch (reply.StopReason)
            {
                case "tool_use":
                    turns++;
                    break;
                case "end_turn" or "stop_sequence":
                    return reply.Text;
                case "pause_turn":
                    if (++pauses > MaxPauses) return "Stopped: the model paused too many times in a row.";
                    continue;
                case "max_tokens" or "model_context_window_exceeded":
                    return Loop.CutOff;
                case "refusal":
                    return Loop.Refused;
                default:
                    return $"Stopped: unexpected stop reason '{reply.StopReason}'.";
            }

            var results = new List<ToolResult>();
            foreach (var call in reply.ToolCalls)
            {
                log($"→ tool_use  {call.Name} {call.Args.ToJsonString()}");
                var result = Loop.Execute(byName, call.Name, call.Id, call.Args, (_, _) => true);
                results.Add(result);
                log($"← result    {(result.IsError ? "[error] " + result.Output : Summary(result.Output))}");
            }

            history.Add(new Turn("user", Results: results));
        }

        return $"Stopped after {MaxTurns} turns without a final answer.";
    }

    static string Summary(string result)
    {
        var found = Document().Match(result);
        if (!found.Success) return result;
        var grade = result.Split('\n').FirstOrDefault(l => l.StartsWith("Grade:")) ?? "";
        return $"top {found.Groups[1].Value}. {grade.Split(" Search again")[0]}";
    }

    public sealed class SearchingStandIn : IChatModel
    {
        public const string Label = "offline stand-in: scripted searcher, not a real model";
        int counter;
        public Usage Usage { get; } = new();
        public int Calls { get; private set; }

        public Task<Reply> Create(string system, List<Turn> history, IReadOnlyList<AgentTool> tools)
        {
            var reply = Next(history, tools);
            var usage = new Usage(Tokens.Estimate(Tokens.PromptText(system, history, tools)), Tokens.Estimate(Tokens.ReplyText(reply)));
            Usage.Add(usage);
            Calls++;
            return Task.FromResult(reply with { Usage = usage });
        }

        Reply Next(List<Turn> history, IReadOnlyList<AgentTool> tools)
        {
            var question = history[0].Text.Split("Question: ")[^1];
            var queries = history.Where(t => t.Reply is not null).SelectMany(t => t.Reply!.ToolCalls)
                .Select(c => (string)c.Args["query"]!).ToList();
            var read = new[] { history[0].Text }.Concat(history.SelectMany(t => t.Results ?? []).Select(r => r.Output))
                .Where(text => text.Contains("<document ")).ToList();
            if (read.Count == 0 && tools.Count > 0) return Search(question);
            var latest = read.Count > 0 ? read[^1] : "";
            var words = queries.Count > 0 ? queries[^1] : question;
            if (latest.Contains("Grade: weak"))
            {
                var better = Rewrite.InShopWords(question);
                return read.Count < MaxSearches && better != words ? Search(better) : new Reply(Answer.NotFound, []);
            }

            var documents = Document().Matches(latest).Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList();
            return new Reply(Answer.ExtractiveFrom(words, documents), []);
        }

        Reply Search(string query) =>
            new("", [new ToolCall($"toolu_offline_{++counter}", "search_help_articles", new JsonObject { ["query"] = query })]);
    }

    public const string CardQuestion = "How many days until a refund shows up on my card?";

    public static string CardTiming(string answer)
    {
        var text = Regex.Replace(Answer.Citation().Replace(answer, "").ToLowerInvariant(), @"\s+", " ").Trim('-', ' ', '.');
        if (Regex.IsMatch(text, @"^(?:a card refund reaches your account(?: in)?|card refunds take) " +
            @"5(?:-|–| to )7 business days after (?:we issue it|issue)$")) return "pass";
        return Regex.IsMatch(text, @"^(?:a card refund arrives within|card refunds take) 24 hours$") ? "fail" : "review";
    }

    public static string OutcomeKind(string answer, List<string> expected, HashSet<string> allowed)
    {
        var cited = Answer.CitationsIn(answer);
        if (answer.Trim() == Answer.NotFound) return expected.Count > 0 ? "idk" : "right";
        if (cited.Count == 0 || !cited.All(allowed.Contains)) return "wrong";
        return cited.Any(expected.Contains) ? "right" : "wrong";
    }

    public static async Task CompareDesigns(IChatModel model, string label, SearchIndex index,
        List<(string Question, List<string> Expected)> golden, List<(string Question, List<string> Expected)> heldOut,
        Action<string>? log = null)
    {
        log ??= Console.WriteLine;
        var questions = golden.Concat(heldOut).ToList();
        log($"Retrieval as a tool: {questions.Count} golden questions ({golden.Count} dev + {heldOut.Count} held out), "
            + $"top {TopK} per search");
        log($"Model:    {label}\n");
        log($"{"design",-33} {"match",7} {"I don't know",14} {"miss",7} {"searches",10} {"model calls",13} {"tokens in",11}");
        (int Right, int NegCalls, string Name)? best = null;
        var heldLine = new List<string>();
        var timings = new List<string>();
        foreach (var (design, name) in Designs)
        {
            var counts = new Dictionary<string, int> { ["right"] = 0, ["idk"] = 0, ["wrong"] = 0 };
            int searches = 0, calls = 0, tokens = 0, heldRight = 0;
            for (var n = 0; n < questions.Count; n++)
            {
                var (question, expected) = questions[n];
                var outcome = await AnswerQuestion(model, question, index, design);
                var kind = OutcomeKind(outcome.Answer, expected, outcome.Allowed);
                if (question == CardQuestion) timings.Add($"{name}: {CardTiming(outcome.Answer)}");
                counts[kind]++;
                if (kind == "right" && n >= golden.Count) heldRight++;
                (searches, calls, tokens) = (searches + outcome.Searches, calls + outcome.Calls, tokens + outcome.TokensIn);
            }

            log($"{name,-33} {$"{counts["right"]}/{questions.Count}",7} {counts["idk"],14} {counts["wrong"],7} "
                + $"{searches,10} {calls,13} {tokens,11:N0}");
            heldLine.Add($"{name} {heldRight}/{heldOut.Count}");
            if (best is null || counts["right"] > best.Value.Right || (counts["right"] == best.Value.Right && -calls > best.Value.NegCalls))
                best = (counts["right"], -calls, name);
        }

        if (timings.Count > 0)
            log("Card timing (separate from source or refusal matches): " + string.Join("; ", timings));
        log($"\nMatches on the {heldOut.Count} held-out questions: {string.Join("; ", heldLine)}");
        log($"Most source or refusal matches, breaking ties by calls: {best!.Value.Name}");
        if (model is SearchingStandIn)
            log("Plumbing only: the searcher is scripted, so this table checks the wiring, not which design is better.");
    }

    public static async Task Run(SearchIndex index, string ask, bool live, bool local, bool compare, string section)
    {
        IChatModel model;
        string label;
        if (live)
        {
            var claude = new ClaudeModel(Answer.SmartModel);
            (model, label) = (claude, $"live: {claude.Model}");
        }
        else if (local)
        {
            (model, label) = (new LocalModel(), $"local: {LocalModel.Model} (Ollama, on this machine)");
        }
        else
        {
            (model, label) = (new SearchingStandIn(), SearchingStandIn.Label);
        }

        if (compare)
        {
            var golden = Path.Combine(section, "golden.json");
            await CompareDesigns(model, label, index, Evaluate.LoadGolden(golden, "dev"), Evaluate.LoadGolden(golden, "held_out"));
            return;
        }

        Console.WriteLine($"Question: {ask}");
        Console.WriteLine($"Mode:     {label}");
        Console.WriteLine($"Design:   agent decides (search_help_articles, at most {MaxSearches} searches)\n");
        var outcome = await AnswerQuestion(model, ask, index, "agent", Console.WriteLine);
        Console.WriteLine($"\nAnswer:\n{outcome.Answer}");
        var cited = Answer.CitationsIn(outcome.Answer);
        var bad = cited.Where(c => !outcome.Allowed.Contains(c)).ToList();
        Console.WriteLine(bad.Count > 0 ? $"\nCitations: {bad.Count} NOT in any search result: {string.Join(", ", bad)}"
            : $"\nCitations: {(cited.Count > 0 ? $"{cited.Count} checked, all point at searched chunks" : "none")}");
        var estimated = live || local ? "" : " (estimated: the stand-in has no real counts)";
        Console.WriteLine($"Cost:     {outcome.Searches} search{(outcome.Searches != 1 ? "es" : "")}, {outcome.Calls} model calls, "
                          + $"about {outcome.TokensIn:N0} tokens in{estimated}");
    }
}
