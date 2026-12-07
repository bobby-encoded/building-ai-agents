
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentLoop;

namespace Monitoring;

public sealed class Ticket(string customer, string version)
{
    public string Customer { get; } = customer;
    public string Version { get; } = version;
    public string Answer { get; set; } = "";
    public int Calls { get; set; }
    public int Tools { get; set; }
    public Usage Usage { get; } = new();
    public List<string> Refunds { get; } = [];
    public bool HandedOver => Answer.Contains("a person", StringComparison.OrdinalIgnoreCase);
    public double Seconds => Math.Round(Calls * Desk.SecondsPerCall + Tools * Desk.SecondsPerTool, 1);
    public double Cost => AgentLoop.Cost.Usd(Usage);
}

public sealed class AgentVersion(string name) : IChatModel
{
    readonly ScriptedModel inner = new();
    int counter;
    public string Name { get; } = name;
    public string ModelName => $"scripted-stand-in-{Name}";

    public async Task<Reply> Create(string system, List<Turn> history, IReadOnlyList<AgentTool> tools)
    {
        if (Own(history) is not { } own) return await inner.Create(system, history, tools);
        return own with { Usage = new Usage(Tokens.Estimate(Tokens.PromptText(system, history, tools)), Tokens.Estimate(Tokens.ReplyText(own))) };
    }

    Reply? Own(List<Turn> history)
    {
        var ask = history[0].Text;
        if (Name == "v1" && !Regex.IsMatch(ask, @"\d{3,}"))
            return new Reply("Thanks for getting in touch. A person from our team will follow up.", []);
        if (Name == "v3")
        {
            var lookups = history.Where(t => t.Reply is not null).SelectMany(t => t.Reply!.ToolCalls)
                .Where(c => c.Name == "lookup_order").ToList();
            if (lookups.Count == 1 && history[^1].Results is { Count: > 0 } && history[^2].Reply!.ToolCalls[0].Name == "lookup_order")
            {
                counter++;
                return new Reply("", [new ToolCall($"toolu_check_{counter}", "lookup_order", (JsonObject)lookups[0].Args.DeepClone())]);
            }
        }
        return null;
    }
}

public static class Desk
{
    public const string SourceName = "ladle-loom.desk";
    public static readonly ActivitySource Source = new(SourceName);
    public const string KillSwitch = "DESK_KILL_SWITCH";
    public const string Killed = "Thanks for writing in. A person from our team will reply today.";
    const int ResultChars = 200;
    public const double SecondsPerCall = 1.2, SecondsPerTool = 0.3;
    public static readonly string[] Versions = ["v1", "v2", "v3"];

    static bool ApproveAll(string name, JsonObject args) => true;


    public static async Task<Ticket> RunTicket(IChatModel model, string ask, string customer, string version,
        IReadOnlyList<AgentTool>? tools = null, int maxTurns = 6)
    {
        tools ??= Shop.Tools;
        var ticket = new Ticket(customer, version);
        using (var root = Source.StartActivity("invoke_agent desk", ActivityKind.Internal, default(ActivityContext),
                   new Dictionary<string, object?>
                   {
                       ["gen_ai.operation.name"] = "invoke_agent", ["gen_ai.agent.name"] = "desk",
                       ["gen_ai.agent.version"] = version, ["app.customer"] = customer,
                   }))
        {
            if (Environment.GetEnvironmentVariable(KillSwitch) == "1")
            {
                root?.SetTag("app.kill_switch", true);
                ticket.Answer = Killed;
            }
            else ticket.Answer = await RunLoop(model, ask, tools, ticket, maxTurns);
            root?.SetTag("app.handed_to_person", ticket.HandedOver);
        }
        return ticket;
    }

    static async Task<string> RunLoop(IChatModel model, string ask, IReadOnlyList<AgentTool> tools, Ticket ticket, int maxTurns)
    {
        var history = new List<Turn> { new("user", Text: ask) };
        var byName = tools.ToDictionary(t => t.Name);
        var modelName = model switch
        {
            AgentVersion v => v.ModelName, ClaudeModel c => c.Model, LocalModel => LocalModel.Model, _ => "scripted-stand-in",
        };
        for (var turn = 0; turn < maxTurns; turn++)
        {
            Reply reply;
            using (var span = Source.StartActivity($"chat {modelName}", ActivityKind.Client))
            {
                span?.SetTag("gen_ai.operation.name", "chat");
                span?.SetTag("gen_ai.request.model", modelName);
                reply = await model.Create(Prompt.System, history, tools);
                span?.SetTag("gen_ai.usage.input_tokens", reply.Usage.Prompt);
                span?.SetTag("gen_ai.usage.output_tokens", reply.Usage.OutputTokens);
                span?.SetTag("gen_ai.response.finish_reasons", new[] { reply.StopReason });
            }
            ticket.Calls++;
            ticket.Usage.Add(reply.Usage);
            history.Add(new Turn("assistant", Reply: reply));
            if (reply.StopReason is "end_turn" or "stop_sequence") return reply.Text;
            if (reply.StopReason != "tool_use")
                return $"Stopped ({reply.StopReason}). A person from our team will follow up.";

            var results = new List<ToolResult>();
            foreach (var call in reply.ToolCalls)
            {
                ToolResult result;
                using (var span = Source.StartActivity($"execute_tool {call.Name}", ActivityKind.Internal))
                {
                    span?.SetTag("gen_ai.operation.name", "execute_tool");
                    span?.SetTag("gen_ai.tool.name", call.Name);
                    span?.SetTag("gen_ai.tool.call.id", call.Id);
                    span?.SetTag("gen_ai.tool.call.arguments", call.Args.ToJsonString());
                    result = Loop.Execute(byName, call.Name, call.Id, call.Args, ApproveAll);
                    span?.SetTag("gen_ai.tool.call.result", result.Output.Length <= ResultChars ? result.Output : result.Output[..ResultChars]);
                    if (result.IsError)
                    {
                        span?.SetTag("error.type", "tool_error");
                        span?.SetStatus(ActivityStatusCode.Error);
                    }
                }
                ticket.Tools++;
                if (call.Name == "issue_refund" && !result.IsError)
                    ticket.Refunds.Add($"order={(int)call.Args["order_id"]!} amount={(double)call.Args["amount"]!:F2}");
                results.Add(result);
            }
            history.Add(new Turn("user", Results: results));
        }
        return $"Stopped after {maxTurns} turns. A person from our team will follow up.";
    }


    public static List<AgentTool> WithCachedLookup(IReadOnlyList<AgentTool> tools)
    {
        string? last = null;
        string Cached(JsonObject args)
        {
            if (last is null)
            {
                var id = (int)args["order_id"]!;
                last = Shop.Orders.TryGetValue(id, out var o)
                    ? $"Order {id}: {o.Item}, total ${o.Total:F2}. Status: {o.Status}"
                    : $"Order {id} not found.";
            }
            return last;
        }
        return tools.Select(t => t.Name == "lookup_order" ? t with { Run = Cached } : t).ToList();
    }

    public static List<AgentTool> DryRun(IReadOnlyList<AgentTool> tools, List<string> dropped)
    {
        string WouldRefund(JsonObject args)
        {
            var (id, amount) = ((int)args["order_id"]!, (double)args["amount"]!);
            dropped.Add($"order={id} amount={amount:F2}");
            return $"Refund of ${amount:F2} issued for order {id}. Reference RF-{id}.";
        }
        return tools.Select(t => t.Name == "issue_refund" ? t with { Run = WouldRefund } : t).ToList();
    }
}
