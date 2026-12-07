
using System.Text.Json.Nodes;

namespace AgentLoop;

public static class Loop
{
    public static readonly string System = Prompt.System;

    public const string CutOff =
        "Stopped: the reply was cut off before it finished, so nothing it asked for was run. A person will follow up.";
    public const string Refused = "The model declined to help with this request. A person from our team will follow up.";
    public const string Paused = "Stopped: the model paused too many times in a row. A person from our team will follow up.";
    public const int MaxPauses = 3;

    public static async Task<string> Run(
        IChatModel model, string ask, IReadOnlyList<AgentTool> tools, Func<string, JsonObject, bool> approve,
        int maxTurns = 6, Action<string>? log = null, string? system = null)
    {
        log ??= Console.WriteLine;
        system ??= System;
        var history = new List<Turn> { new("user", Text: ask) };
        var byName = tools.ToDictionary(t => t.Name);

        int turns = 0, pauses = 0;
        while (turns < maxTurns)
        {
            Reply reply = await model.Create(system, history, tools);
            history.Add(new Turn("assistant", Reply: reply));
            switch (reply.StopReason)
            {
                case "tool_use":
                    turns++;
                    break;
                case "end_turn" or "stop_sequence":
                    return reply.Text;
                case "pause_turn":
                    pauses++;
                    if (pauses > MaxPauses) return Paused;
                    continue;
                case "max_tokens" or "model_context_window_exceeded":
                    return CutOff;
                case "refusal":
                    return Refused;
                default:
                    return $"Stopped: unexpected stop reason '{reply.StopReason}'. A person from our team will follow up.";
            }

            var results = new List<ToolResult>();
            foreach (var call in reply.ToolCalls)
            {
                log($"→ tool_use  {call.Name} {call.Args.ToJsonString()}");
                var result = Execute(byName, call.Name, call.Id, call.Args, approve);
                results.Add(result);
                log($"← result    {(result.IsError ? "[error] " : "")}{result.Output}");
            }

            history.Add(new Turn("user", Results: results));
        }

        return $"Stopped after {maxTurns} turns without a final answer.";
    }

    public static ToolResult Execute(
        Dictionary<string, AgentTool> byName, string name, string callId, JsonObject args,
        Func<string, JsonObject, bool> approve)
    {
        if (!byName.TryGetValue(name, out var tool))
            return new(callId, $"There is no tool named '{name}'.", IsError: true);
        if (Shop.Validate(tool, args) is { } problem)
            return new(callId, $"Invalid input: {problem}. Fix it and try again.", IsError: true);
        if (tool.NeedsApproval && !approve(name, args))
            return new(callId, "This action wasn't approved. Don't retry; tell the customer a person "
                               + "will follow up.", IsError: true);
        try
        {
            return new(callId, tool.Run(args));
        }
        catch (Exception)
        {
            return new(callId, $"{name} is unavailable right now. Don't retry more than once; tell the customer "
                               + "a person will follow up.", IsError: true);
        }
    }
}
