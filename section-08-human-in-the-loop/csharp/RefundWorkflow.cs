using Microsoft.Agents.AI.Workflows;

namespace DurableAgents;

public static class RefundWorkflow
{
    public const int MaxTurns = 8;

    public static Workflow Build(string runId)
    {
        var agent = new AgentTurn();
        var tools = new ToolRunner(runId);
        RequestPort approval = RequestPort.Create<ToolWork, ToolWork>("Approval");

        return new WorkflowBuilder(agent)
            .AddEdge(agent, tools)
            .AddEdge(tools, agent)
            .AddEdge(tools, approval)
            .AddEdge(approval, tools)
            .WithOutputFrom(agent)
            .Build();
    }
}

[SendsMessage(typeof(ToolWork))]
[YieldsOutput(typeof(string))]
internal sealed class AgentTurn() : Executor<TurnInput>("AgentTurn")
{
    private const string StateKey = "history";
    private List<Turn> history = [];

    public override async ValueTask HandleAsync(TurnInput message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        if (message.Ticket is not null)
        {
            history.Add(new Turn("user", [new Block("text", Text: message.Ticket)]));
        }
        else
        {
            history.Add(new Turn("user", message.ToolResults!));
        }

        int turn = history.Count(t => t.Role == "assistant") + 1;
        if (turn > RefundWorkflow.MaxTurns)
        {
            await context.YieldOutputAsync($"Stopped after {RefundWorkflow.MaxTurns} turns (stop condition).", cancellationToken);
            return;
        }

        Console.WriteLine($"  [run]    model turn {turn}");
        Reply reply = await Retry.RunAsync(() => Model.NextTurnAsync(history), "model");
        history.Add(new Turn("assistant", reply.Blocks));
        while (reply.StopReason == "pause_turn" && turn++ < RefundWorkflow.MaxTurns)
        {
            reply = await Retry.RunAsync(() => Model.NextTurnAsync(history), "model");
            history.Add(new Turn("assistant", reply.Blocks));
        }

        if (Model.StoppedEarly(reply.StopReason) is string problem)
        {
            await context.YieldOutputAsync(problem, cancellationToken);
            return;
        }

        List<Block> calls = reply.Blocks.Where(b => b.Type == "tool_use").ToList();
        if (calls.Count == 0)
        {
            string text = string.Join(" ", reply.Blocks.Where(b => b.Type == "text").Select(b => b.Text));
            await context.YieldOutputAsync(text, cancellationToken);
            return;
        }

        await context.SendMessageAsync(new ToolWork(calls, []), targetId: "ToolRunner", cancellationToken: cancellationToken);
    }

    protected override ValueTask OnCheckpointingAsync(IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        return context.QueueStateUpdateAsync(StateKey, history, cancellationToken: cancellationToken);
    }

    protected override async ValueTask OnCheckpointRestoredAsync(IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        history = await context.ReadStateAsync<List<Turn>>(StateKey, cancellationToken: cancellationToken) ?? [];
        Console.WriteLine($"  [restore] AgentTurn history: {history.Count} turns loaded from the checkpoint");
    }
}

[SendsMessage(typeof(TurnInput))]
[SendsMessage(typeof(ToolWork))]
internal sealed class ToolRunner(string runId) : Executor<ToolWork>("ToolRunner")
{
    public override async ValueTask HandleAsync(ToolWork message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var done = new List<Block>(message.Done);
        var remaining = new Queue<Block>(message.Calls);
        bool? decision = message.Approved;

        while (remaining.Count > 0)
        {
            Block call = remaining.Peek();
            if (Desk.NeedsApproval.Contains(call.Name!))
            {
                if (decision is null)
                {
                    double left = Desk.ParkUntilDeadline(runId);
                    Console.WriteLine($"  [wait]   {call.Name} needs approval -> RequestPort 'Approval' (deadline in {left:F1} days)");
                    await context.SendMessageAsync(new ToolWork([.. remaining], done), targetId: "Approval", cancellationToken: cancellationToken);
                    return;
                }

                if (decision == false)
                {
                    remaining.Dequeue();
                    string reason = message.TimedOut ? "timed out after 3 days" : "rejected by a human";
                    done.Add(Desk.Result(call, $"Refund not issued: approval {reason}. Do not retry.", isError: true));
                    decision = null;
                    continue;
                }

                decision = null;
            }

            remaining.Dequeue();
            Console.WriteLine($"  [run]    tool:{call.Name}");
            Block result;
            try
            {
                result = await Retry.RunAsync(() => Task.FromResult(Desk.RunTool(call, runId)), $"tool:{call.Name}",
                    attempts: Desk.HandOff.Contains(call.Name!) ? Desk.EmailTries : 5);
            }
            catch (TransientException error) when (Desk.HandOff.Contains(call.Name!))
            {
                result = Desk.HandToPerson(call, runId, error.Message);
            }
            Chaos.MaybeCrash(call.Name!);
            done.Add(result);
        }

        await context.SendMessageAsync(new TurnInput(null, done), targetId: "AgentTurn", cancellationToken: cancellationToken);
    }
}
