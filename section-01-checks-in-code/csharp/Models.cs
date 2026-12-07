
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Messages;

namespace AgentLoop;

public sealed record ToolCall(string Id, string Name, JsonObject Args);

public sealed class Usage(int InputTokens = 0, int OutputTokens = 0, int CacheRead = 0, int CacheWrite = 0)
{
    public int InputTokens { get; private set; } = InputTokens;
    public int OutputTokens { get; private set; } = OutputTokens;
    public int CacheRead { get; private set; } = CacheRead;
    public int CacheWrite { get; private set; } = CacheWrite;
    public int Prompt => InputTokens + CacheRead + CacheWrite;

    public void Add(Usage other)
    {
        InputTokens += other.InputTokens;
        OutputTokens += other.OutputTokens;
        CacheRead += other.CacheRead;
        CacheWrite += other.CacheWrite;
    }
}

public sealed record Reply(string Text, List<ToolCall> ToolCalls, object? Raw = null, string? StopReason = null, Usage? Usage = null)
{
    public string? StopReason { get; init; } = StopReason ?? (ToolCalls.Count > 0 ? "tool_use" : "end_turn");
    public Usage Usage { get; init; } = Usage ?? new();
}

public sealed record ToolResult(string CallId, string Output, bool IsError = false);

public sealed record Turn(string Role, string Text = "", Reply? Reply = null, List<ToolResult>? Results = null);

public interface IChatModel
{
    Task<Reply> Create(string system, List<Turn> history, IReadOnlyList<AgentTool> tools);
}

public static class Tokens
{
    public const int MaxTokens = 16_000;

    public static int Estimate(string text) => text.Length / 4;

    public static string PromptText(string system, List<Turn> history, IReadOnlyList<AgentTool> tools)
    {
        var parts = new List<string> { system };
        foreach (var t in tools)
        {
            parts.Add(t.Name);
            parts.Add(t.Description);
            parts.AddRange(t.Fields.Select(f => $"{f.Name} {f.Type} {f.Description}"));
        }
        foreach (var turn in history)
        {
            parts.Add(turn.Reply is { } reply ? ReplyText(reply) : turn.Text);
            parts.AddRange((turn.Results ?? []).Select(r => r.Output));
        }
        return string.Join("\n", parts);
    }

    public static string ReplyText(Reply reply) =>
        string.Join("\n", new[] { reply.Text }.Concat(reply.ToolCalls.Select(c => $"{c.Name} {c.Args.ToJsonString()}")));
}

public sealed class ClaudeModel(string? model = null) : IChatModel
{
    private readonly AnthropicClient client = new();
    public string Model { get; } = model
        ?? (Environment.GetEnvironmentVariable("CLAUDE_MODEL") is { Length: > 0 } m ? m : "claude-sonnet-5-5");
    public Usage Usage { get; } = new();
    public int Calls { get; private set; }

    public async Task<Reply> Create(string system, List<Turn> history, IReadOnlyList<AgentTool> tools)
    {
        Message message = await client.Messages.Create(new MessageCreateParams
        {
            Model = Model,
            MaxTokens = Tokens.MaxTokens,
            CacheControl = new CacheControlEphemeral(),
            System = system,
            Tools = tools.Select(t => new ToolUnion(new Tool
            {
                Name = t.Name,
                Description = t.Description,
                InputSchema = new InputSchema
                {
                    Properties = t.Schema()["properties"]!.AsObject()
                        .ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)),
                    Required = t.Required,
                },
            })).ToList(),
            Messages = history.Select(ToParam).ToList(),
        });

        var calls = message.Content
            .Select(b => b.TryPickToolUse(out ToolUseBlock? use) ? use : null)
            .OfType<ToolUseBlock>()
            .Select(u => new ToolCall(u.ID, u.Name, JsonSerializer.SerializeToNode(u.Input)!.AsObject()))
            .ToList();
        var text = string.Join("", message.Content.Select(b => b.TryPickText(out TextBlock? t) ? t.Text : ""));
        var u = message.Usage;
        var usage = new Usage((int)u.InputTokens, (int)u.OutputTokens, (int)(u.CacheReadInputTokens ?? 0),
            (int)(u.CacheCreationInputTokens ?? 0));
        Usage.Add(usage);
        Calls++;
        return new Reply(text, calls, message.Content, message.StopReason?.Raw() ?? "end_turn", usage);
    }

    private static MessageParam ToParam(Turn turn)
    {
        if (turn.Role == "assistant")
        {
            var raw = (IReadOnlyList<ContentBlock>)turn.Reply!.Raw!;
            return new AssistantMessageParam { Content = raw.Select(Echo).ToList() };
        }

        if (turn.Results is { Count: > 0 } results)
        {
            return new UserMessageParam { Content = results.Select(r => (ContentBlockParam)new ToolResultBlockParam
                {
                    ToolUseID = r.CallId, Content = r.Output, IsError = r.IsError,
                }).ToList(),
            };
        }

        return new UserMessageParam { Content = turn.Text };
    }

    private static ContentBlockParam Echo(ContentBlock block)
    {
        if (block.TryPickToolUse(out ToolUseBlock? use))
            return new ToolUseBlockParam { ID = use.ID, Name = use.Name, Input = use.Input };
        if (block.TryPickText(out TextBlock? text))
            return new TextBlockParam { Text = text.Text };
        if (block.TryPickThinking(out ThinkingBlock? thinking))
            return new ThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature };
        if (block.TryPickRedactedThinking(out RedactedThinkingBlock? redacted))
            return new RedactedThinkingBlockParam { Data = redacted.Data };
        throw new NotSupportedException("This lesson only echoes text, thinking and tool_use blocks.");
    }
}

public sealed partial class ScriptedModel : IChatModel
{
    private int counter;
    public Usage Usage { get; } = new();
    public int Calls { get; private set; }
    public List<Usage> PerCall { get; } = [];

    public Task<Reply> Create(string system, List<Turn> history, IReadOnlyList<AgentTool> tools)
    {
        var reply = Next(history);
        var usage = new Usage(Tokens.Estimate(Tokens.PromptText(system, history, tools)), Tokens.Estimate(Tokens.ReplyText(reply)));
        Usage.Add(usage);
        PerCall.Add(usage);
        Calls++;
        return Task.FromResult(reply with { Usage = usage });
    }

    private Reply Next(List<Turn> history)
    {
        var ask = history[0].Text;
        var wantsRefund = RefundWords().IsMatch(ask);
        var match = OrderNumber().Match(ask);
        var done = (from t in history where t.Reply is not null
                    from c in t.Reply!.ToolCalls
                    from u in history where u.Results is not null
                    from r in u.Results! where r.CallId == c.Id
                    select (c.Name, r)).GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.Last().r);

        if (!match.Success) return new("Which order is this about? Please share the order number.", []);
        var orderId = int.Parse(match.Value, CultureInfo.InvariantCulture);

        if (!done.TryGetValue("lookup_order", out var lookup))
            return Call("lookup_order", new JsonObject { ["order_id"] = orderId });
        if (lookup.Output.Contains("not found"))
            return new($"I couldn't find order {orderId}. Could you check the number?", []);
        if (!wantsRefund) return new($"Here's the latest: {lookup.Output}", []);

        if (!done.ContainsKey("get_refund_policy")) return Call("get_refund_policy", []);
        if (!done.TryGetValue("issue_refund", out var refund))
        {
            var total = double.Parse(Total().Match(lookup.Output).Groups[1].Value, CultureInfo.InvariantCulture);
            return Call("issue_refund", new JsonObject { ["order_id"] = orderId, ["amount"] = total });
        }

        return refund.IsError
            ? new("I can't issue that refund right now. A person from our team will follow up today.", [])
            : new($"Sorry about that. {refund.Output} It reaches your card in 5-7 business days.", []);
    }

    private Reply Call(string name, JsonObject args) =>
        new("", [new ToolCall($"toolu_offline_{++counter}", name, args)]);

    [GeneratedRegex("refund|broken|cracked|damaged", RegexOptions.IgnoreCase)]
    private static partial Regex RefundWords();

    [GeneratedRegex(@"\d{3,}")]
    private static partial Regex OrderNumber();

    [GeneratedRegex(@"total \$(\d+\.\d{2})")]
    private static partial Regex Total();
}
