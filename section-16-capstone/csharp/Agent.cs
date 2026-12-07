
namespace LadleLoom;

public sealed class Turn
{
    public string Text { get; set; } = "";
    public string Handoff { get; set; } = "";
    public List<Step> Steps { get; init; } = [];
    public List<Msg> Messages { get; init; } = [];
}

public static class AgentLoop
{
    public static Obj ModelEvent(Step step)
    {
        var u = step.Usage;
        return new Obj
        {
            ["type"] = "model", ["model"] = step.Model, ["input_tokens"] = u.InputTokens, ["output_tokens"] = u.OutputTokens,
            ["cache_read"] = u.CacheRead, ["cache_write"] = u.CacheWrite, ["seconds"] = Fmt.Round(step.Seconds, 3),
            ["estimated"] = step.Estimated, ["stop"] = step.Stop, ["tool_calls"] = step.Calls.Select(c => c.Name).ToList(),
        };
    }

    public static async Task<Turn> Run(IModel model, string system, List<Msg> messages, Toolbox toolbox, double spent = 0.0)
    {
        var turn = new Turn { Messages = [.. messages] };
        var maxCalls = Config.Budget.Long("max_model_calls");
        for (var i = 0; i < maxCalls; i++)
        {
            if (spent > Config.Budget.Num("max_cost_per_ticket_usd"))
            {
                turn.Handoff = $"cost ceiling: ${Fmt.Fixed(spent, 4)} spent on this ticket";
                return turn;
            }
            Step step;
            using (var span = Telemetry.Chat(model))
            {
                try
                {
                    step = await model.Next(system, turn.Messages, [.. Tools.Specs.Where(s => toolbox.Allowed.Contains(s.Name))]);
                }
                catch (ModelUnavailable e)
                {
                    Telemetry.ChatFailed(span, e.Kind);
                    turn.Handoff = $"model unavailable: {e.Kind}";
                    toolbox.Events.Add(new Obj { ["type"] = "model_error", ["model"] = model.Name, ["kind"] = e.Kind });
                    return turn;
                }
                Telemetry.ChatDone(span, step);
            }
            turn.Steps.Add(step);
            spent += ModelSetup.Price(step.Model, step.Usage);
            toolbox.Events.Add(ModelEvent(step));
            if (step.Calls.Count > 0)
            {
                turn.Messages.Add(new Msg { Role = "assistant", Text = step.Text, Calls = step.Calls, Raw = step.Raw });
                var results = new List<ToolResult>();
                foreach (var call in step.Calls)
                {
                    var (content, isError) = await toolbox.Call(call.Name, call.Args, call.Id);
                    results.Add(new ToolResult(call.Id, content, isError));
                }
                turn.Messages.Add(new Msg { Role = "tool", Results = results });
                continue;
            }
            if (step.Stop == "end_turn")
            {
                turn.Text = step.Text;
                turn.Messages.Add(new Msg { Role = "assistant", Text = step.Text, Raw = step.Raw });
                return turn;
            }
            turn.Handoff = $"model stopped: {step.Stop}";
            return turn;
        }
        turn.Handoff = $"step budget: {maxCalls} model calls";
        return turn;
    }
}
