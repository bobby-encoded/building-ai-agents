
using System.Text.Json;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace WorkflowPatterns;

public sealed class LlmChatClient(ILlm llm, Tier tier) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        var system = string.Join("\n", list.Where(m => m.Role == ChatRole.System).Select(m => m.Text));
        var user = list.Last(m => m.Role == ChatRole.User).Text;
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, await llm.Ask(system, user, tier)));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
            yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }
}

internal sealed class LlmStep(string id, IChatClient llm, string instructions) : Executor<string, string>(id)
{
    public override async ValueTask<string> HandleAsync(string message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var response = await llm.GetResponseAsync([new(ChatRole.System, instructions), new(ChatRole.User, message)],
            cancellationToken: cancellationToken);
        return response.Text.Trim();
    }
}

internal sealed class CodeStep(string id, Func<string, string> rule) : Executor<string, string>(id)
{
    public override ValueTask<string> HandleAsync(string message, IWorkflowContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(rule(message));
}

public sealed record Routed(string Label, string Ticket);

internal sealed class Classifier(IChatClient llm) : Executor<string, Routed>("Classify")
{
    public override async ValueTask<Routed> HandleAsync(string message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var response = await llm.GetResponseAsync([
            new(ChatRole.System, "Classify the support ticket. Reply with exactly one word: refund, technical, or general."),
            new(ChatRole.User, message)], cancellationToken: cancellationToken);
        return new Routed(response.Text.Trim().ToLowerInvariant().Trim('.'), message);
    }
}

internal sealed class DeskStep(string id, IChatClient llm, string instructions) : Executor<Routed, string>(id)
{
    public override async ValueTask<string> HandleAsync(Routed message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var response = await llm.GetResponseAsync([new(ChatRole.System, instructions), new(ChatRole.User, message.Ticket)],
            cancellationToken: cancellationToken);
        return response.Text.Trim();
    }
}

public static class Maf
{
    public static async Task Run(ILlm llm)
    {
        IChatClient fast = new LlmChatClient(llm, Tier.Fast), smart = new LlmChatClient(llm, Tier.Smart);

        Console.WriteLine("== 2.6a The chain as a MAF workflow: executors + edges, the gate is a conditional edge");
        var extract = new LlmStep("Extract", fast, "Extract the order number and the issue from the customer message. "
            + "Reply with JSON only: {\"order_id\": number or null, \"issue\": \"damaged\" | \"late\" | \"other\"}.");
        var gate = new CodeStep("Gate", raw => Patterns.GateFacts(raw) is { } problem ? "STOP: " + problem : raw);
        var draft = new LlmStep("Draft", smart, "Draft a short, friendly reply (under 80 words) from these facts. "
            + "Mention the order number. Never guarantee dates.");
        var askForOrder = new CodeStep("AskForOrder", _ => "Could you share your order number? It's in your confirmation email.");
        var chain = new WorkflowBuilder(extract)
            .AddEdge(extract, gate)
            .AddEdge<string>(gate, draft, condition: r => r is not null && !r.StartsWith("STOP"))
            .AddEdge<string>(gate, askForOrder, condition: r => r is not null && r.StartsWith("STOP"))
            .WithOutputFrom(draft, askForOrder)
            .Build();
        foreach (var ticket in new[] { Desk.Damaged, Desk.NoOrder })
        {
            Console.WriteLine($"  {"ticket",-10} {ticket}");
            await RunWorkflow(chain, ticket);
        }

        Console.WriteLine("\n== 2.6b The router as a MAF workflow: a switch edge on the classifier's output");
        var classify = new Classifier(fast);
        var refund = new DeskStep("RefundDesk", smart, Patterns.Handlers["refund"].System);
        var technical = new DeskStep("TechnicalDesk", smart, Patterns.Handlers["technical"].System);
        var general = new DeskStep("GeneralDesk", fast, Patterns.Handlers["general"].System);
        var router = new WorkflowBuilder(classify)
            .AddSwitch(classify, sw => sw
                .AddCase<Routed>(t => t?.Label == "refund", [refund])
                .AddCase<Routed>(t => t?.Label == "technical", [technical])
                .WithDefault([general]))
            .WithOutputFrom(refund, technical, general)
            .Build();
        foreach (var ticket in Desk.Tickets)
        {
            Console.WriteLine($"  {"ticket",-10} {ticket}");
            await RunWorkflow(router, ticket);
        }
        Console.WriteLine("\n  Same behaviour as Patterns.cs. What the graph adds: named steps you can watch, and checkpoints a run can resume from.");
    }

    private static async Task RunWorkflow(Workflow workflow, string input)
    {
        await using StreamingRun run = await InProcessExecution.RunStreamingAsync(workflow, input);
        await foreach (WorkflowEvent evt in run.WatchStreamAsync())
        {
            if (evt is ExecutorCompletedEvent done && done.Data is not null)
                Console.WriteLine($"  {done.ExecutorId,-14} {(done.Data is Routed r ? r.Label : done.Data)}");
            else if (evt is WorkflowErrorEvent error)
                Console.WriteLine($"  error          {error.Exception?.Message}");
        }
    }
}
