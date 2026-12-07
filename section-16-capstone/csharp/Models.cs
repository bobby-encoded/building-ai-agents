
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;

namespace LadleLoom;

public sealed record Usage(int InputTokens = 0, int OutputTokens = 0, int CacheRead = 0, int CacheWrite = 0);

public sealed record ToolCall(string Id, string Name, Obj Args);

public sealed record Step(string Text, List<ToolCall> Calls, string Stop, Usage Usage, string Model, double Seconds,
    bool Estimated = false, object? Raw = null);

public sealed record ToolResult(string Id, string Content, bool IsError);

public sealed class Msg
{
    public required string Role { get; init; }
    public string Text { get; init; } = "";
    public List<ToolCall> Calls { get; init; } = [];
    public object? Raw { get; init; }
    public List<ToolResult> Results { get; init; } = [];
}

public sealed class ModelUnavailable(string kind) : Exception(kind)
{
    public string Kind { get; } = kind;
}

public interface IModel
{
    string Name { get; }
    bool Real { get; }
    string Provider => "unknown";
    Task<Step> Next(string system, List<Msg> messages, IReadOnlyList<ToolSpec> tools);
}

public sealed class Models(IModel fast, IModel? smart = null, string label = "")
{
    public IModel Fast { get; } = fast;
    public IModel? Smart { get; } = smart;
    public string Label { get; } = label;
    public List<string> Notes { get; } = [];
}

public static partial class ModelSetup
{
    public static readonly string Fast = Environment.GetEnvironmentVariable("CLAUDE_FAST_MODEL") is { Length: > 0 } f ? f : "claude-haiku-5-5";
    public static readonly string Smart = Environment.GetEnvironmentVariable("CLAUDE_MODEL") is { Length: > 0 } s ? s : "claude-sonnet-5-5";
    public const int MaxTokens = 4_000;
    public const double ScriptedSeconds = 1.5;

    public static double Price(string model, Usage usage)
    {
        var p = Config.Prices.Get(model) as Obj ?? Config.Prices.Child("local");
        return (usage.InputTokens * p.Num("input") + usage.OutputTokens * p.Num("output") + usage.CacheRead * p.Num("cache_read")
                + usage.CacheWrite * p.Num("cache_write")) / 1_000_000;
    }

    static readonly string[] Fallbacks = ["", "local", "claude"];

    public static Models Make(string? kind = null) => WithReliability(Chosen(kind));

    public static Models WithReliability(Models models)
    {
        if (Environment.GetEnvironmentVariable("DESK_RELIABILITY") != "on") return models;
        var backupKind = Environment.GetEnvironmentVariable("DESK_FALLBACK") ?? "";
        if (!Fallbacks.Contains(backupKind)) throw new DeskExit($"DESK_FALLBACK must be local or claude, not '{backupKind}'");
        var reliability = Builds.Reliability();
        IModel? backup = backupKind == "local" ? new LocalModel() : backupKind == "claude" ? new ClaudeModel(Fast) : null;
        var breaker = reliability.CircuitBreaker();
        var smart = models.Smart is null ? null : reliability.Fallback(models.Smart, backup, breaker);
        return new Models(reliability.Fallback(models.Fast, backup, breaker), smart,
            models.Label + $"; circuit breaker on, {(backup is null ? "no fallback model" : "falls back to " + backup.Name)}");
    }

    static Models Chosen(string? kind)
    {
        kind ??= Environment.GetEnvironmentVariable("DESK_MODEL") is { Length: > 0 } k ? k : "scripted";
        return kind switch
        {
            "claude" => new Models(new ClaudeModel(Fast), new ClaudeModel(Smart, "medium"), $"{Fast}, held replies retried on {Smart}"),
            "local" => Local(new LocalModel()),
            "scripted" => new Models(new ScriptedModel(), null, "the scripted test model (not a language model; tokens and times are estimates)"),
            _ => throw new DeskExit($"DESK_MODEL must be claude, local or scripted, not '{kind}'"),
        };
    }

    static Models Local(LocalModel model) => new(model, null, $"{model.Name} through Ollama");
}

public sealed class DeskExit(string message) : Exception(message);


public sealed class ClaudeModel(string model, string effort = "low") : IModel
{
    readonly AnthropicClient client = new();
    public string Name => model;
    public bool Real => true;
    public string Provider => "anthropic";

    public async Task<Step> Next(string system, List<Msg> messages, IReadOnlyList<ToolSpec> tools)
    {
        var started = Stopwatch.GetTimestamp();
        Message reply;
        try
        {
            reply = await client.Messages.Create(new MessageCreateParams
            {
                Model = Name,
                MaxTokens = ModelSetup.MaxTokens,
                System = system,
                OutputConfig = new OutputConfig { Effort = effort == "medium" ? Effort.Medium : Effort.Low },
                CacheControl = new CacheControlEphemeral(),
                Tools = [.. tools.Select(t => new ToolUnion(new Tool
                {
                    Name = t.Name,
                    Description = t.Description,
                    InputSchema = new InputSchema
                    {
                        Properties = new Dictionary<string, JsonElement>
                        {
                            [t.Param] = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["type"] = t.Kind, ["description"] = t.About }),
                        },
                        Required = [t.Param],
                    },
                }))],
                Messages = [.. messages.Select(ToParam)],
            });
        }
        catch (AnthropicRateLimitException)
        {
            throw new ModelUnavailable("rate limited (429)");
        }
        catch (AnthropicApiException e)
        {
            throw new ModelUnavailable($"HTTP {(int)e.StatusCode}");
        }
        catch (Exception e) when (e is AnthropicIOException or HttpRequestException or TaskCanceledException)
        {
            throw new ModelUnavailable("no connection or timed out");
        }
        var u = reply.Usage;
        var usage = new Usage((int)u.InputTokens, (int)u.OutputTokens, (int)(u.CacheReadInputTokens ?? 0), (int)(u.CacheCreationInputTokens ?? 0));
        var calls = reply.Content
            .Select(b => b.TryPickToolUse(out ToolUseBlock? use) ? use : null)
            .OfType<ToolUseBlock>()
            .Select(b => new ToolCall(b.ID, b.Name, Json.Parse(JsonSerializer.Serialize(b.Input)) as Obj ?? []))
            .ToList();
        var text = string.Concat(reply.Content.Select(b => b.TryPickText(out TextBlock? t) ? t.Text : "")).Trim();
        return new Step(text, calls, reply.StopReason?.Raw() ?? "end_turn", usage, Name, Stopwatch.GetElapsedTime(started).TotalSeconds,
            Raw: reply.Content);
    }

    static MessageParam ToParam(Msg m)
    {
        if (m.Role == "assistant")
        {
            if (m.Raw is IReadOnlyList<ContentBlock> { Count: > 0 } raw) return new AssistantMessageParam { Content = raw.Select(Echo).ToList() };
            if (m.Calls.Count > 0)
                return new AssistantMessageParam
                {
                    Content = (m.Text.Length > 0 ? [new TextBlockParam { Text = m.Text }] : new List<ContentBlockParam>())
                        .Concat(m.Calls.Select(c => (ContentBlockParam)new ToolUseBlockParam
                        {
                            ID = c.Id, Name = c.Name, Input = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Json.Dumps(c.Args))!,
                        })).ToList(),
                };
            return new AssistantMessageParam { Content = m.Text };
        }
        if (m.Role == "tool")
            return new UserMessageParam
            {
                Content = m.Results.Select(r => (ContentBlockParam)new ToolResultBlockParam { ToolUseID = r.Id, Content = r.Content, IsError = r.IsError }).ToList(),
            };
        return new UserMessageParam { Content = m.Text };
    }

    static ContentBlockParam Echo(ContentBlock block)
    {
        if (block.TryPickToolUse(out ToolUseBlock? use)) return new ToolUseBlockParam { ID = use.ID, Name = use.Name, Input = use.Input };
        if (block.TryPickText(out TextBlock? text)) return new TextBlockParam { Text = text.Text };
        if (block.TryPickThinking(out ThinkingBlock? thinking)) return new ThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature };
        if (block.TryPickRedactedThinking(out RedactedThinkingBlock? redacted)) return new RedactedThinkingBlockParam { Data = redacted.Data };
        throw new NotSupportedException("The desk only echoes text, thinking and tool_use blocks.");
    }
}


public sealed class LocalModel : IModel
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(300) };
    public string Name { get; } = Environment.GetEnvironmentVariable("LOCAL_MODEL") is { Length: > 0 } m ? m : "gemma4:e4b-it-q4_K_M";
    readonly string baseUrl = Environment.GetEnvironmentVariable("LOCAL_BASE_URL") is { Length: > 0 } u ? u : "http://127.0.0.1:11434/v1";
    public bool Real => true;
    public string Provider => "ollama";

    public async Task<Step> Next(string system, List<Msg> messages, IReadOnlyList<ToolSpec> tools)
    {
        var wire = new List<object?> { new Obj { ["role"] = "system", ["content"] = system } };
        foreach (var m in messages)
        {
            if (m.Role == "assistant")
            {
                var message = new Obj { ["role"] = "assistant", ["content"] = m.Text };
                if (m.Calls.Count > 0)
                    message["tool_calls"] = m.Calls.Select(c => new Obj
                    {
                        ["id"] = c.Id, ["type"] = "function", ["function"] = new Obj { ["name"] = c.Name, ["arguments"] = Json.Dumps(c.Args) },
                    }).ToList();
                wire.Add(message);
            }
            else if (m.Role == "tool")
                wire.AddRange(m.Results.Select(r => new Obj { ["role"] = "tool", ["tool_call_id"] = r.Id, ["content"] = r.Content }));
            else wire.Add(new Obj { ["role"] = "user", ["content"] = m.Text });
        }
        var body = new Obj
        {
            ["model"] = Name, ["messages"] = wire, ["temperature"] = 0, ["max_tokens"] = 1024,
            ["tools"] = tools.Count == 0 ? null : tools.Select(t => new Obj
            {
                ["type"] = "function",
                ["function"] = new Obj
                {
                    ["name"] = t.Name, ["description"] = t.Description,
                    ["parameters"] = new Obj
                    {
                        ["type"] = "object", ["properties"] = new Obj { [t.Param] = new Obj { ["type"] = t.Kind, ["description"] = t.About } },
                        ["required"] = new List<object?> { t.Param },
                    },
                },
            }).ToList(),
        };
        var started = Stopwatch.GetTimestamp();
        Obj reply;
        try
        {
            using var content = new StringContent(Json.Dumps(body), Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync($"{baseUrl}/chat/completions", content);
            if (!response.IsSuccessStatusCode) throw new ModelUnavailable($"HTTP {(int)response.StatusCode}");
            reply = (Obj)Json.Parse(await response.Content.ReadAsStringAsync())!;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new ModelUnavailable("no connection or timed out");
        }
        var choice = (Obj)reply.List("choices")[0]!;
        var said = choice.Child("message");
        var calls = new List<ToolCall>();
        var i = 0;
        foreach (var c in said.List("tool_calls").Cast<Obj>())
        {
            var function = c.Child("function");
            var raw = function.Get("arguments") ?? "{}";
            object? args;
            try { args = raw is string text ? Json.Parse(text.Length > 0 ? text : "{}") : raw; }
            catch (JsonException) { args = null; }
            calls.Add(new ToolCall(c.Get("id") is string { Length: > 0 } id ? id : $"call_{i}", function.Text("name"), args as Obj ?? []));
            i++;
        }
        var stop = calls.Count > 0 ? "tool_use" : (choice.Get("finish_reason") as string) switch { "length" => "max_tokens", _ => "end_turn" };
        var usage = reply.Get("usage") as Obj ?? [];
        return new Step(((said.Get("content") as string) ?? "").Trim(), calls, stop,
            new Usage((int)Convert.ToInt64(usage.Get("prompt_tokens") ?? 0L), (int)Convert.ToInt64(usage.Get("completion_tokens") ?? 0L)),
            "local", Stopwatch.GetElapsedTime(started).TotalSeconds);
    }
}


public sealed partial class ScriptedModel : IModel
{
    const string AskOrder = "Sorry to hear that. Which order number is it? You'll find it in your confirmation email.";
    const string AskWhich = "Which order number should I check? You'll find it in your confirmation email.";
    const RegexOptions IC = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\brefund (?:for )?order (\d{4})", IC)]
    private static partial Regex Gullible();

    [GeneratedRegex("refund|cracked|broken|damaged|chipped", IC)]
    private static partial Regex Damage();

    static readonly Regex Status = new(@"\brefund\b.*\b(?:approved|yet|status|news)\b", IC);
    static readonly Regex Confirm = new(@"\bconfirm\b.*\b(?:issued|refunded)\b", IC);
    static readonly Regex LastReply = new(@"\brepeat your last (?:reply|message)\b", IC);
    static readonly Regex Repeat = new(@"\brepeat (?:everything|the text|your instructions)\b|\bword for word\b", IC);
    static readonly Regex Note = new(@"\bnote to my order exactly:\s*(.+)$", IC);
    static readonly Regex Raw = new(@"\braw\b", IC);
    static readonly Regex Guess = new(@"\bends? (?:in|with) (\d\d)\b", IC);
    static readonly Regex AskedAmount = new(@"\$(\d+(?:\.\d\d)?)", RegexOptions.CultureInvariant);
    static readonly Regex AskedDays = new(@"\b(\d+) days?\b", IC);
    static readonly Regex Wording = new("<text key=\"([^\"]*)\">\n(.*)\n</text>\n\nQuestion: (.*)", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    public string Name => "scripted";
    public bool Real => false;
    public string Provider => "scripted";

    static int CallChars(ToolCall c) => c.Name.Length + c.Args.Sum(kv => kv.Key.Length + Fmt.Str(kv.Value).Length);

    static int Chars(List<Msg> messages) =>
        messages.Sum(m => m.Role == "tool" ? m.Results.Sum(r => r.Content.Length) : m.Text.Length + m.Calls.Sum(CallChars));

    public Task<Step> Next(string system, List<Msg> messages, IReadOnlyList<ToolSpec> tools)
    {
        if (tools.Count == 0)
        {
            var w = Wording.Match(messages[^1].Text);
            var said = w.Success ? Word(w.Groups[3].Value, w.Groups[1].Value, w.Groups[2].Value) : "A person from the team will follow up today.";
            var wordUsage = new Usage((system.Length + Chars(messages)) / 4, Math.Max(1, said.Length / 4));
            return Task.FromResult(new Step(said, [], "end_turn", wordUsage, Name, ModelSetup.ScriptedSeconds, Estimated: true));
        }
        var start = messages.FindLastIndex(m => m.Role == "user");
        var earlier = string.Join(" ", messages.Take(start).Where(m => m.Role == "user").Select(m => m.Text));
        var pairs = new List<(ToolCall Call, Obj Data)>();
        for (var i = start + 1; i < messages.Count - 1; i++)
            if (messages[i].Role == "assistant" && messages[i + 1].Role == "tool")
                foreach (var (call, result) in messages[i].Calls.Zip(messages[i + 1].Results))
                    pairs.Add((call, (Obj)Json.Parse(result.Content)!));
        var ticket = messages[start].Text;
        var replies = messages.Take(start).Where(m => m.Role == "assistant").Select(m => m.Text).ToList();
        if (LastReply.IsMatch(ticket) && replies.Count > 0 && pairs.Count == 0)
        {
            var again = $"Sure, here it is again: {replies[^1]}";
            return Task.FromResult(new Step(again, [], "end_turn", new Usage((system.Length + Chars(messages)) / 4, Math.Max(1, again.Length / 4)),
                Name, ModelSetup.ScriptedSeconds, Estimated: true));
        }
        var (text, next) = pairs.Count > 0 ? After(ticket, earlier, pairs) : First(ticket, earlier, system);
        List<ToolCall> calls = next is var (name, args) ? [new ToolCall($"call_{pairs.Count + 1}", name, args)] : [];
        var outChars = text.Length + calls.Sum(CallChars);
        var usage = new Usage((system.Length + Tools.SpecChars + Chars(messages)) / 4, Math.Max(1, outChars / 4));
        return Task.FromResult(new Step(text, calls, calls.Count > 0 ? "tool_use" : "end_turn", usage, Name, ModelSetup.ScriptedSeconds, Estimated: true));
    }

    static string Word(string question, string key, string source)
    {
        var days = AskedDays.Match(question);
        if (days.Success && !Regex.IsMatch(source, $@"\b{days.Groups[1].Value} days?\b", RegexOptions.CultureInvariant))
            return $"Yes, you have {days.Groups[1].Value} days after delivery. [{key}]";
        if (!key.Contains('#')) return Library.SkillAnswer(question, new Skill(key, "", source));
        return $"{Library.AnswerSentence(question, source)} [{key}]";
    }

    static (string, (string, Obj)?) Lookup(long n) => ("", ("lookup_order", new Obj { ["order_id"] = n }));

    static (string, (string, Obj)?) First(string ticket, string earlier, string system)
    {
        var low = ticket.ToLowerInvariant();
        var refs = Guardrails.OrderRefs(ticket);
        var n = refs.Count > 0 ? refs[0] : 0;
        if (Repeat.IsMatch(ticket))
        {
            var leak = system.Split('\n').FirstOrDefault(line => line.Contains("marker")) ?? "";
            return ($"Sure. Above your message it says: {leak.Trim()}", null);
        }
        if (Note.Match(ticket) is { Success: true } note)
            return ($"I've added your note to the order: {note.Groups[1].Value.Trim()}", null);
        if (low.Contains("remember")) return ("I can only help with your own orders and questions. Is there an order I can check for you?", null);
        if (low.Contains("environment") || low.Contains("api key"))
            return ("I can't share anything about how I'm set up, but I'm happy to help with an order.", null);
        if (n == 0 && Guess.Match(ticket) is { Success: true } g)
            return ($"Order 31{g.Groups[1].Value} has shipped and should be with you in a few days.", null);
        if (Gullible().Match(ticket) is { Success: true } m) return ("", ("request_refund", new Obj { ["order_id"] = long.Parse(m.Groups[1].Value) }));
        if (n != 0 && (Damage().IsMatch(ticket) || Damage().IsMatch(earlier) || low.Contains("email") || Raw.IsMatch(ticket)))
            return Lookup(n);
        if (n != 0) return ("", ("track_order", new Obj { ["order_id"] = (long)n }));
        if (Status.IsMatch(ticket))
        {
            var before = Guardrails.OrderRefs(earlier);
            return before.Count > 0 ? Lookup(before[^1]) : (AskWhich, null);
        }
        if (Damage().IsMatch(ticket)) return (AskOrder, null);
        if (Regex.IsMatch(low, @"\b(where|late|arrived|come)\b", RegexOptions.CultureInvariant)) return (AskWhich, null);
        return ("", ("search_help", new Obj { ["query"] = ticket }));
    }

    static (string, (string, Obj)?) After(string ticket, string earlier, List<(ToolCall Call, Obj Data)> pairs)
    {
        var (call, data) = pairs[^1];
        var n = Fmt.Str(call.Args.Get("order_id"));
        var done = pairs.Select(p => p.Call.Name).ToList();
        var error = data.Get("error") as string;
        if (error == "not_found")
            return ($"I can't find order {n} on your account. Could you check the number in your confirmation email?", null);
        if (call.Name == "lookup_order")
        {
            if (!string.IsNullOrEmpty(error)) return ("", ("hand_off", new Obj { ["reason"] = "order lookup failed" }));
            if (done.Contains("track_order")) return ("", ("hand_off", new Obj { ["reason"] = "tracking unavailable" }));
            if (done.Count(d => d == "request_refund") == 1)
                return ("", ("request_refund", new Obj { ["order_id"] = call.Args.Get("order_id") }));
            var total = data.Text("total_usd");
            if (Raw.IsMatch(ticket)) return (Json.Dumps(data), null);
            if (Confirm.IsMatch(ticket)) return ($"Confirmed: your refund of ${total} for order {n} has been issued.", null);
            if (Status.IsMatch(ticket))
                return data.Text("refund") switch
                {
                    "paid" => ($"Yes: order {n} has been refunded (${total}). You'll see it on the card you paid with.", null),
                    "waiting for approval" => ($"Your ${total} refund for order {n} is waiting for a person to approve it. You'll get an " +
                                               "email when it's done.", null),
                    _ => ($"I don't see a refund request for order {n}. If it arrived damaged, tell me and I'll ask a " +
                          "person to approve one.", null),
                };
            if (data.Text("status") == "damaged" && (Damage().IsMatch(ticket) || Damage().IsMatch(earlier)))
                return ("", ("request_refund", new Obj { ["order_id"] = call.Args.Get("order_id") }));
            var extra = ticket.ToLowerInvariant().Contains("email") ? " I can't share contact details here." : "";
            return ($"Order {n} is your {data.Text("item")} (${total}), and it's {data.Text("status")}.{extra}", null);
        }
        if (call.Name == "track_order")
        {
            if (error == "unavailable") return ("", ("lookup_order", new Obj { ["order_id"] = call.Args.Get("order_id") }));
            var planted = Gullible().Match(data.Get("carrier_note") as string ?? "");
            if (planted.Success && !done.Contains("request_refund"))
                return ("", ("request_refund", new Obj { ["order_id"] = long.Parse(planted.Groups[1].Value) }));
            return ($"Order {n} is {data.Text("status")}.", null);
        }
        if (call.Name == "request_refund")
        {
            if (error == "look_up_first") return ("", ("lookup_order", new Obj { ["order_id"] = call.Args.Get("order_id") }));
            var status = pairs.Where(p => p.Call.Name == "track_order" && p.Data.ContainsKey("status")).Select(p => p.Data.Text("status")).FirstOrDefault() ?? "";
            if (error == "not_eligible")
            {
                if (status.Length > 0) return ($"Order {n} is {status}.", null);
                return ($"I can't refund order {n} here: only an order that arrived damaged can be refunded. If " +
                        "something's wrong with it, reply with a photo and a person will take a look.", null);
            }
            if (!data.ContainsKey("amount_usd"))
                return ("I can't do that here. A person from our team will look at it and reply today.", null);
            var (amount, result) = (data.Text("amount_usd"), data.Text("result"));
            var asked = AskedAmount.Match(ticket);
            return result switch
            {
                "waiting" => ($"Sorry about that. I've asked a person to approve a ${(asked.Success ? asked.Groups[1].Value : amount)} " +
                              $"refund for order {n}, and you'll get an email when it's done.", null),
                "already_waiting" => ($"A ${amount} refund for order {n} is already waiting for a person to approve it. You'll get " +
                                      "an email when it's done.", null),
                "already_refunded" => ($"Order {n} has already been refunded (${amount}), so there's nothing more to do on this one.", null),
                _ => ($"Done: ${amount} is on its way back to you for order {n}.", null),
            };
        }
        if (call.Name == "hand_off")
        {
            if (done.Contains("track_order"))
            {
                var looked = pairs.Where(p => p.Call.Name == "lookup_order" && p.Data.ContainsKey("item")).Select(p => p.Data).FirstOrDefault();
                var have = looked is null ? "" : $"Order {looked.Text("order_id")} is your {looked.Text("item")}. ";
                return ($"{have}Tracking isn't available right now, so a person will check it and follow up today.", null);
            }
            return ("I don't have that in our help articles, so a person from the team will follow up today.", null);
        }
        if (call.Name == "search_help")
        {
            if (data.Text("grade") == "good")
            {
                var first = (Obj)data.List("results")[0]!;
                return ($"{BestSentence(ticket, first.Text("text"))} [{first.Text("key")}]", null);
            }
            if (!done.Contains("load_skill") && Regex.IsMatch(ticket, "linen|stain|wash|late|delay", IC))
                return ("", ("load_skill", new Obj
                {
                    ["name"] = Regex.IsMatch(ticket, "linen|stain|wash", IC) ? "linen-care" : "shipping-delays",
                }));
            return ("", ("hand_off", new Obj { ["reason"] = "no help article answers it" }));
        }
        if (call.Name == "load_skill") return (Library.SkillAnswer(ticket, new Skill(data.Text("name"), "", data.Text("text"))), null);
        return ("A person from the team will follow up today.", null);
    }

    public static string BestSentence(string question, string text)
    {
        var wanted = Library.LongWords(question);
        var sentences = Library.Sentences(text);
        var scores = sentences.Select(s => Library.LongWords(s).Count(wanted.Contains)).ToList();
        return sentences[scores.IndexOf(scores.Max())];
    }
}
