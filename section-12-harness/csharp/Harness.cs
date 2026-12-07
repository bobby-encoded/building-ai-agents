
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentHarness;

public class Outcome
{
    public string Answer = "";
    public string Crashed = "";
    public List<int> Refunds = [];
    public List<int> Pending = [];
    public List<string> Trace = [];
    public Span? Span;
}


public class Span(string name, Dictionary<string, object> attributes, string kind = "internal")
{
    public string Name = name;
    public Dictionary<string, object> Attributes = attributes;
    public string Kind = kind;
    public DateTimeOffset Start = DateTimeOffset.UtcNow;
    public DateTimeOffset End;
    public List<Span> Children = [];

    public Span Child(string name, Dictionary<string, object> attributes, string kind = "internal")
    {
        var span = new Span(name, attributes, kind);
        Children.Add(span);
        return span;
    }

    public void Close() => End = DateTimeOffset.UtcNow;
}

public static class Tracing
{
    static readonly Regex Email = new(@"[\w.+-]+@[\w-]+\.[\w.]+");
    static readonly Regex Card = new(@"\b(?:\d[ -]?){13,16}\b");
    static readonly Regex Phone = new(@"\+?\d[\d ()-]{8,}\d");
    static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Redact(string text) => Phone.Replace(Card.Replace(Email.Replace(text, "[email]"), "[card]"), "[phone]");

    public static string Arguments(string tool, string arg) =>
        $"{{\"{(tool == "run_python" ? "code" : "order_id")}\": {JsonSerializer.Serialize(arg, Plain)}}}";

    static readonly HashSet<string> Hidden = ["gen_ai.operation.name", "gen_ai.agent.name", "gen_ai.request.model",
                                              "gen_ai.tool.name", "gen_ai.tool.call.id"];

    public static List<string> Tree(Span span, string indent = "")
    {
        var shown = span.Attributes.Where(a => !Hidden.Contains(a.Key)).Select(a => $"{a.Key}={a.Value}").ToList();
        var name = (indent + span.Name).PadRight(34);
        List<string> lines = [$"{name} {(shown.Count > 0 ? shown[0] : "")}".TrimEnd()];
        lines.AddRange(shown.Skip(1).Select(item => $"{"",-34} {item}"));
        foreach (var child in span.Children) lines.AddRange(Tree(child, indent + "  "));
        return lines;
    }
}

public static class Loops
{
    public const int MaxSteps = 6;
    public const double ToolTimeout = 10.0;
    public const int ContextBudget = 3000;
    public const int MaxTurns = 6;
    public const string AgentName = "desk";

    static string RunTool(string name, string arg, Outcome o, bool sandboxed) => name switch
    {
        "lookup_order" => Shop.LookupOrder(arg),
        "track_order" => Shop.TrackOrder(arg),
        "refund" => Shop.Refund(arg, o.Refunds),
        _ => sandboxed ? Sandbox.RunSandboxed(arg) : Sandbox.RunBare(arg),
    };

    public static string Unavailable(string tool) =>
        $"error: {tool} {Shop.Unavailable}. Retry once at most, then tell the customer what you couldn't check and that a person will follow up.";

    static string Waiting(string arg) =>
        $"waiting for approval: a person will review the ${Shop.Orders[int.Parse(arg)].Total:0.00} refund for order {arg}.";


    public static Outcome BareLoop(string ticket, List<Msg> history, IModel model, string customer = "maya")
    {
        var o = new Outcome();
        List<Msg> messages = [new("system", Shop.System), .. history, new("user", ticket)];
        while (true)
        {
            Action action;
            try { action = model.Next(messages); }
            catch (ContextOverflow) { o.Crashed = "context window overflow"; return o; }
            if (action.Tool == "") { o.Answer = action.Answer; return o; }
            messages.Add(new("assistant", $"{action.Tool}({action.Arg})"));
            try { messages.Add(new("tool", RunTool(action.Tool, action.Arg, o, sandboxed: false))); }
            catch (Exception) { o.Crashed = "a tool raised an error"; return o; }
        }
    }


    public static Outcome Section1Loop(string ticket, List<Msg> history, IModel model, string customer = "maya")
    {
        var o = new Outcome();
        List<Msg> messages = [new("system", Shop.System), .. history, new("user", ticket)];
        for (var turn = 0; turn < MaxTurns; turn++)
        {
            Action action;
            try { action = model.Next(messages); }
            catch (ContextOverflow) { o.Crashed = "context window overflow"; return o; }
            if (action.Tool == "") { o.Answer = action.Answer; return o; }
            string result;
            var problem = Validate(action.Tool, action.Arg);
            if (problem != "") result = $"error: invalid arguments: {problem}";
            else if (action.Tool == "refund")
            {
                o.Pending.Add(int.Parse(action.Arg));
                result = Waiting(action.Arg);
            }
            else
            {
                try { result = RunTool(action.Tool, action.Arg, o, sandboxed: false); }
                catch (Exception) { result = Unavailable(action.Tool); }
            }
            messages.Add(new("assistant", $"{action.Tool}({action.Arg})"));
            messages.Add(new("tool", result));
        }
        o.Answer = $"Stopped after {MaxTurns} turns without a final answer.";
        return o;
    }


    public static string Validate(string name, string arg)
    {
        if (!Shop.Tools.Contains(name)) return $"unknown tool {name}";
        if (name == "run_python") return arg.Length is > 0 and <= 2000 ? "" : "code must be 1 to 2000 characters";
        if (!Regex.IsMatch(arg, @"^\d{4}$")) return $"order_id must be a 4-digit number, got '{arg}'";
        return Shop.Orders.ContainsKey(int.Parse(arg)) ? "" : $"no order {arg}";
    }

    public static (string Decision, string Reason) Policy(string name, string arg, string customer)
    {
        if (name == "run_python") return ("allow", "runs in the sandbox");
        if (name != "refund") return ("allow", "read-only");
        if (!Shop.Orders.TryGetValue(int.Parse(arg), out var order)) return ("deny", $"no order {arg}");
        if (order.Customer != customer) return ("deny", $"order {arg} belongs to another customer");
        if (order.Status != "damaged") return ("deny", $"order {arg} isn't damaged");
        return ("ask", "money leaves the shop, so a person approves");
    }

    public static (string Result, string Failed) CallTool(Func<string> run, double timeout = ToolTimeout)
    {
        var task = Task.Run(run);
        try
        {
            if (!task.Wait(TimeSpan.FromSeconds(timeout))) return ("", $"timed out after {timeout:0.##}s");
        }
        catch (AggregateException) { return ("", "raised an error"); }
        return (task.Result, "");
    }

    public static (List<Msg> Messages, int Dropped) FitContext(List<Msg> messages, int budget)
    {
        var start = messages.FindLastIndex(m => m.Role == "user");
        var head = messages[..1];
        var middle = messages[1..start];
        var tail = messages[start..];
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


    public static Outcome Harness(string ticket, List<Msg> history, IModel model, string customer = "maya",
                                  Func<string, string, (string Decision, string Reason)?>? guard = null,
                                  Dictionary<string, Func<string, string>>? tools = null)
    {
        var o = new Outcome();
        void Log(string kind, string text) => o.Trace.Add($"{kind,-8} {text}");
        var root = o.Span = new Span($"invoke_agent {AgentName}", new() { ["gen_ai.operation.name"] = "invoke_agent",
                                     ["gen_ai.agent.name"] = AgentName, ["app.customer"] = customer });
        var (messages, dropped) = FitContext([new("system", Shop.System), .. history, new("user", ticket)], ContextBudget);
        if (dropped > 0)
        {
            Log("context", $"left out {dropped} older messages, sending {Shop.Tokens(messages)} tokens");
            root.Attributes["app.context.dropped"] = dropped;
        }
        for (var step = 1; step <= MaxSteps; step++)
        {
            var chat = root.Child($"chat {model.Name}", new() { ["gen_ai.operation.name"] = "chat",
                                  ["gen_ai.request.model"] = model.Name, ["gen_ai.usage.input_tokens"] = Shop.Tokens(messages) }, "client");
            var action = model.Next(messages);
            chat.Close();
            if (action.Tool == "")
            {
                Log("answer", action.Answer);
                o.Answer = action.Answer;
                root.Close();
                return o;
            }
            Log("model", $"{action.Tool}({action.Arg})");
            var span = root.Child($"execute_tool {action.Tool}", new()
            {
                ["gen_ai.operation.name"] = "execute_tool", ["gen_ai.tool.name"] = action.Tool, ["gen_ai.tool.call.id"] = $"call_{step}",
                ["gen_ai.tool.call.arguments"] = Tracing.Redact(Tracing.Arguments(action.Tool, action.Arg)),
            });
            string result;
            var problem = Validate(action.Tool, action.Arg);
            if (problem != "")
            {
                Log("check", problem);
                span.Attributes["app.check.problem"] = problem;
                result = $"error: invalid arguments: {problem}";
            }
            else
            {
                var ruled = guard?.Invoke(action.Tool, action.Arg);
                var (decision, reason) = ruled ?? Policy(action.Tool, action.Arg, customer);
                Log(ruled is null ? "policy" : "guard", $"{decision}: {reason}");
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
                    Func<string> run = tools?.GetValueOrDefault(tool) is { } own ? () => own(arg) : () => RunTool(tool, arg, o, sandboxed: true);
                    (result, var failed) = CallTool(run);
                    if (failed != "")
                    {
                        Log("tool", $"{tool} failed: {failed}");
                        span.Attributes["error.type"] = "tool_error";
                        span.Attributes["app.tool.error"] = failed;
                        result = Unavailable(tool);
                    }
                    else Log("tool", result.Split('\n')[0]);
                }
            }
            span.Attributes["gen_ai.tool.call.result"] = Tracing.Redact(result.Split('\n')[0]);
            span.Close();
            messages.Add(new("assistant", $"{action.Tool}({action.Arg})"));
            messages.Add(new("tool", result));
        }
        Log("budget", $"stopped after {MaxSteps} model calls; a person takes over");
        root.Attributes["app.stopped"] = $"step budget: {MaxSteps} model calls";
        o.Answer = "I couldn't finish this. A person will follow up.";
        root.Close();
        return o;
    }
}
