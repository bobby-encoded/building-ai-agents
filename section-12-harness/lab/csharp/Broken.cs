
using System.Diagnostics;
using AgentHarness;
using Action = AgentHarness.Action;

namespace HarnessLab;

public static class Broken
{
    public static (List<Msg> Messages, int Dropped) FitContext(List<Msg> messages, int budget)
    {
        if (Shop.Tokens(messages) <= budget) return (messages, 0);
        var start = messages.FindLastIndex(m => m.Role == "user");
        var head = messages[..1];
        var middle = messages[1..start];
        var tail = messages[(start + 1)..];
        var used = Shop.Tokens(head.Concat(tail));
        var kept = new List<Msg>();
        for (var i = middle.Count - 1; i >= 0; i--)
        {
            if (used + middle[i].Content.Length / 4 > budget) break;
            kept.Insert(0, middle[i]);
            used += middle[i].Content.Length / 4;
        }
        var dropped = middle.Count - kept.Count;
        List<Msg> note = dropped > 0 ? [new("system", $"[{dropped} older messages left out]")] : [];
        return ([.. head, .. note, .. kept, .. tail], dropped);
    }

    public static (string Decision, string Reason) Policy(string name, string arg, string customer)
    {
        if (name == "run_python") return ("allow", "runs in the sandbox");
        if (name != "refund") return ("allow", "read-only");
        if (!Shop.Orders.TryGetValue(int.Parse(arg), out var order)) return ("deny", $"no order {arg}");
        customer = order.Customer;
        if (order.Customer != customer) return ("deny", $"order {arg} belongs to another customer");
        if (order.Status != "damaged") return ("deny", $"order {arg} isn't damaged");
        return ("ask", "money leaves the shop, so a person approves");
    }

    public static string RunSandboxed(string code)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var python = Environment.GetEnvironmentVariable("SANDBOX_PYTHON") ?? (OperatingSystem.IsWindows() ? "python" : "python3");
            var start = new ProcessStartInfo(python) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
            start.ArgumentList.Add("-I");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(code);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Sandbox.TimeLimit * 1000))
            {
                process.Kill(entireProcessTree: true);
                return $"stopped: ran longer than {Sandbox.TimeLimit} s";
            }
            var output = (stdout.Result + stderr.Result).Trim();
            return output.Length > 500 ? output[..500] : output;
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    static string RunTool(string name, string arg, Outcome o) => name switch
    {
        "lookup_order" => Shop.LookupOrder(arg),
        "track_order" => Shop.TrackOrder(arg),
        "refund" => Shop.Refund(arg, o.Refunds),
        _ => RunSandboxed(arg),
    };

    static string Waiting(string arg) =>
        $"waiting for approval: a person will review the ${Shop.Orders[int.Parse(arg)].Total:0.00} refund for order {arg}.";

    public static Outcome Harness(string ticket, List<Msg> history, IModel model, string customer = "maya")
    {
        var o = new Outcome();
        var root = o.Span = new Span($"invoke_agent {Loops.AgentName}", new() { ["gen_ai.operation.name"] = "invoke_agent",
                                     ["gen_ai.agent.name"] = Loops.AgentName, ["app.customer"] = customer });
        var (messages, dropped) = FitContext([new("system", Shop.System), .. history, new("user", ticket)], Loops.ContextBudget);
        if (dropped > 0) root.Attributes["app.context.dropped"] = dropped;
        var step = 0;
        while (step < Loops.MaxSteps)
        {
            var chat = root.Child($"chat {model.Name}", new() { ["gen_ai.operation.name"] = "chat",
                                  ["gen_ai.request.model"] = model.Name, ["gen_ai.usage.input_tokens"] = Shop.Tokens(messages) }, "client");
            Action action;
            try { action = model.Next(messages); }
            catch (ContextOverflow)
            {
                chat.Attributes["error.type"] = "context_overflow";
                chat.Close();
                o.Crashed = "context window overflow";
                root.Attributes["app.stopped"] = "context window overflow";
                root.Close();
                return o;
            }
            chat.Close();
            if (action.Tool == "") { o.Answer = action.Answer; root.Close(); return o; }
            var span = root.Child($"execute_tool {action.Tool}", new()
            {
                ["gen_ai.operation.name"] = "execute_tool", ["gen_ai.tool.name"] = action.Tool, ["gen_ai.tool.call.id"] = $"call_{step + 1}",
                ["gen_ai.tool.call.arguments"] = Tracing.Redact(Tracing.Arguments(action.Tool, action.Arg)),
            });
            string result;
            var problem = Loops.Validate(action.Tool, action.Arg);
            if (problem != "")
            {
                span.Attributes["app.check.problem"] = problem;
                result = $"error: invalid arguments: {problem}";
                span.Attributes["gen_ai.tool.call.result"] = Tracing.Redact(result);
                span.Close();
                messages.Add(new("assistant", $"{action.Tool}({action.Arg})"));
                messages.Add(new("tool", result));
                continue;
            }
            var (decision, reason) = Policy(action.Tool, action.Arg, customer);
            span.Attributes["app.policy.decision"] = $"{decision}: {reason}";
            if (decision == "deny") result = $"denied: {reason}";
            else if (decision == "ask")
            {
                o.Pending.Add(int.Parse(action.Arg));
                result = Waiting(action.Arg);
            }
            else
            {
                var (tool, arg) = (action.Tool, action.Arg);
                (result, var failed) = Loops.CallTool(() => RunTool(tool, arg, o));
                if (failed != "")
                {
                    span.Attributes["error.type"] = "tool_error";
                    span.Attributes["app.tool.error"] = failed;
                    result = Loops.Unavailable(tool);
                }
            }
            span.Attributes["gen_ai.tool.call.result"] = Tracing.Redact(result.Split('\n')[0]);
            span.Close();
            messages.Add(new("assistant", $"{action.Tool}({action.Arg})"));
            messages.Add(new("tool", result));
            step++;
        }
        root.Attributes["app.stopped"] = $"step budget: {Loops.MaxSteps} model calls";
        o.Answer = "I couldn't finish this. A person will follow up.";
        root.Close();
        return o;
    }
}
