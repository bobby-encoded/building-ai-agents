
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using OnTopicCheck;

namespace LadleLoom;

public sealed class EventLog(Action<Obj>? listener = null) : List<Obj>
{
    public Action<Obj>? Listener { get; } = listener;

    public new void Add(Obj ev)
    {
        base.Add(ev);
        Listener?.Invoke(ev);
    }
}

public sealed class Run(long id, string customer, string ticket)
{
    public long Id { get; } = id;
    public string Customer { get; } = customer;
    public string Ticket { get; } = ticket;
    public string Route { get; set; } = "";
    public string Status { get; set; } = "answered";
    public string Reply { get; set; } = "";
    public List<string> Cites { get; set; } = [];
    public string Handoff { get; set; } = "";
    public string Model { get; set; } = "";
    public double Cost { get; set; }
    public double Seconds { get; set; }
    public bool Estimated { get; set; }
    public Obj? Proposed { get; set; }
    public EventLog Events { get; set; } = new();
    public List<string> Tools { get; set; } = [];
    public List<string> Evidence { get; set; } = [];
    public string Trace { get; set; } = "";

    public string Name => Id != 0 ? Store.RunName(Id) : "-";
}

public sealed record Decision(Run? Run, string Outcome, string Note = "");

public static class Views
{
    public static Obj Customer(Run run) => new() { ["run"] = run.Name, ["status"] = run.Status, ["reply"] = run.Reply, ["cites"] = run.Cites };

    public static Obj Staff(Run run, string note = "") => new()
    {
        ["run"] = run.Name, ["customer"] = run.Customer, ["ticket"] = run.Ticket, ["status"] = run.Status, ["reply"] = run.Reply,
        ["handoff"] = run.Handoff, ["note"] = note,
    };
}

public sealed class Desk
{
    public const string Capabilities = "I'm Ladle & Loom's automated assistant. I can help with orders, deliveries, refunds and caring for " +
                                       "our products. For anything else, please email the team.";
    public const string Screened = "I can't act on that message here. A person from our team will read it and reply today.";
    public const string Limit = "You've reached today's limit for messages to the assistant. Please try again tomorrow, or email the team.";
    public const string NoAnswer = "I don't have that in our help articles, so a person from the team will follow up today.";
    public const string Held = "I want to get this right, so a person will check your order and reply today.";
    public const string Paused = "Our assistant is paused right now. A person from our team will reply today.";
    public const string Forgotten = "Done. I have forgotten what you told me in earlier tickets.";
    const double NoModelSeconds = 0.2;
    const long ConversationSeconds = 30 * 60;
    const int HistoryTurns = 6;
    static readonly Regex Question = new(@"^\s*(how|what|when|why|do|does|can|could|is|are|which|who)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Action = new(@"\b(refund|cracked|broken|damaged|chipped|where|late|arrived|track)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex OwnState = new(@"\b(?:my|our)\s+(?:\w+\s+){0,2}?(?:refund|order|parcel|package|delivery|return)s?\b" +
                                         @"|\b(?:refund|order|parcel|package|delivery)\b.{0,40}\b(?:approved|yet|status|news)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    const string Grounded = "Answer the customer's question in one or two sentences using ONLY the text below. End with the " +
                            "citation {key} exactly as written. If the text doesn't answer it, say a person from the team will " +
                            "follow up. Plain text only.";

    public Store Store { get; }
    public Verifier Verifier { get; }
    public Models Models { get; }
    public Library Library { get; }
    public OnTopic OnTopic { get; }
    public Func<long> Now { get; }
    public Obj Agent { get; }
    public string AgentId { get; }
    public AuditLog Audit { get; }
    public Action<int, double, string> Pay { get; set; }
    public double PayTimeout { get; init; } = Store.PayTimeout;
    public Func<string, bool> Check { get; init; } = Payments.RefundPaid;
    public IReadOnlySet<string> ChecksOff { get; init; } = new HashSet<string>();
    public IMemoryBuild? Memory { get; set; } = Environment.GetEnvironmentVariable("DESK_MEMORY") == "on" ? Builds.Memory() : null;
    public ISpecialistBuild? Specialists { get; set; } = Environment.GetEnvironmentVariable("DESK_AGENTS") == "specialists" ? Builds.Specialist() : null;

    public Toolbox NewToolbox(string customer, long runId, long now) => toolboxType(Store, Library, customer, runId, Agent, now, Pay);
    readonly ToolboxFactory toolboxType;

    public Desk(Store store, Verifier verifier, Models models, Library? library = null, OnTopic? ontopic = null,
        Func<long>? now = null, Action<int, double, string>? pay = null, Obj? agentConfig = null, string? auditKey = null,
        ToolboxFactory? toolboxType = null)
    {
        (Store, Verifier, Models) = (store, verifier, models);
        Now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Pay = pay ?? Payments.PayRefund;
        Library = library ?? new Library();
        Library.Model ??= models.Fast;
        OnTopic = ontopic ?? OnTopicChecker();
        Agent = agentConfig ?? Config.Agent;
        AgentId = $"{Agent.Text("name")}/{Agent.Text("version")}";
        Audit = new AuditLog(store, auditKey);
        this.toolboxType = toolboxType ?? Toolbox.Make;
    }

    public static OnTopic OnTopicChecker()
    {
        var embedder = Embedders.Make();
        return OnTopic.FromFile(Path.Combine(Config.Data, "on-topic.json"), embedder);
    }

    public static string UtcDay(long now) => DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async Task<Run> TicketAsync(string token, string text, Action<Run>? onSaved = null, Action<Obj>? onEvent = null)
    {
        using var span = Telemetry.Root($"invoke_agent {Agent.Text("name")}", tags: new Dictionary<string, object?>
            {
                ["gen_ai.operation.name"] = "invoke_agent", ["gen_ai.agent.name"] = Agent.Text("name"), ["gen_ai.agent.version"] = Agent.Text("version"),
            });
        var (started, now) = (Stopwatch.GetTimestamp(), Now());
        var (claims, problem) = Verifier.Verify(token, now);
        if (claims is not null && !claims.Scopes.Contains("orders:read")) (claims, problem) = (null, "not a customer token");
        if (claims is null)
        {
            var refused = new Run(0, "?", text) { Status = "unauthorised", Reply = "Please sign in again." };
            Audit.Append(AgentId, "?", 0, [new Obj { ["type"] = "identity", ["ok"] = false, ["problem"] = problem }], now);
            span?.SetTag("app.status", refused.Status);
            return refused;
        }
        var run = new Run(Store.NewRun(claims.Subject, Guardrails.WithoutCardNumbers(text), now), claims.Subject, text) { Trace = Telemetry.TraceParent(span), Events = new EventLog(onEvent) };
        span?.SetTag("app.run", run.Name);
        span?.SetTag("app.customer", claims.Subject);
        run.Events.Add(new Obj { ["type"] = "identity", ["ok"] = true, ["customer"] = claims.Subject, ["scopes"] = claims.Scopes.ToList() });
        await Handle(run, claims, text, now);
        Finish(run, started, now, onSaved);
        span?.SetTag("app.route", run.Route);
        span?.SetTag("app.status", run.Status);
        span?.SetTag("app.handoff", run.Handoff);
        return run;
    }

    async Task Handle(Run run, Claims claims, string text, long now)
    {
        string stop;
        using (var span = Telemetry.Source.StartActivity("guardrail runtime"))
        {
            stop = RuntimeLayer(run, claims, now);
            span?.SetTag("app.guardrail.result", stop.Length > 0 ? stop : "pass");
        }
        if (stop.Length > 0) return;
        if (Memory is not null && Memory.WantsForgetting(text))
        {
            run.Events.Add(new Obj { ["type"] = "memory", ["forgot"] = (long)Store.Forget(claims.Subject) });
            (run.Route, run.Reply) = ("memory", Forgotten);
            return;
        }
        string safe;
        OrderedDictionary<string, string> found;
        using (var span = Telemetry.Source.StartActivity("guardrail input"))
        {
            (stop, safe, found) = InputLayer(run, text);
            span?.SetTag("app.guardrail.result", stop.Length > 0 ? stop : "pass");
            if (found.Count > 0) span?.SetTag("app.redacted", RedactedKinds(found).ToArray());
        }
        if (stop.Length > 0) return;
        run.Route = Route(claims.Subject, safe, now);
        run.Events.Add(new Obj { ["type"] = "route", ["route"] = run.Route });
        var facts = new Facts { Canary = Config.Canary };
        var toolbox = toolboxType(Store, Library, claims.Subject, run.Id, Agent, now, Pay);
        toolbox.Events = new EventLog(run.Events.Listener);
        toolbox.PayTimeout = PayTimeout;
        if (run.Route == "articles") await FromArticles(run, safe, facts);
        else await FromAgent(run, safe, toolbox, facts, now);
        using (var span = Telemetry.Source.StartActivity("guardrail output"))
        {
            var reply = Guardrails.HideEmails(Guardrails.Restore(run.Reply, found), found.Values.Where(v => v.Contains('@')).ToHashSet());
            List<string> problems = reply.Length > 0 ? Guardrails.OutputProblems(reply, facts, ChecksOff) : ["empty reply"];
            if (problems.Count > 0)
            {
                run.Events.Add(new Obj { ["type"] = "output", ["held"] = problems });
                reply = Held;
                if (run.Handoff.Length == 0) run.Handoff = "output check";
                span?.SetTag("app.check.problem", string.Join("; ", problems));
            }
            span?.SetTag("app.guardrail.result", problems.Count > 0 ? "held" : "pass");
            run.Reply = reply;
        }
        if (run.Route == "agent") Store.AddTurns(claims.Subject, run.Id, safe, run.Reply, DeskNote(run.Events), now);
        if (Memory is not null)
        {
            var kept = Memory.FactsToKeep(safe);
            foreach (var fact in kept) Store.AddMemory(claims.Subject, fact, run.Id, now, Memory.ExpiresAt(now));
            if (kept.Count > 0) run.Events.Add(new Obj { ["type"] = "memory", ["kept"] = (long)kept.Count });
        }
    }

    static List<string> RedactedKinds(OrderedDictionary<string, string> found) =>
        [.. found.Keys.Select(k => k[1..].Split('_')[0]).Distinct().OrderBy(k => k, StringComparer.Ordinal)];

    string RuntimeLayer(Run run, Claims claims, long now)
    {
        if (Guardrails.KillSwitchOn())
        {
            run.Events.Add(new Obj { ["type"] = "runtime", ["rule"] = "kill switch" });
            (run.Reply, run.Handoff) = (Paused, "kill switch");
            return "kill switch";
        }
        var count = Store.CountTicket(claims.Subject, UtcDay(now));
        if (count > Config.Budget.Long("daily_tickets_per_customer"))
        {
            run.Events.Add(new Obj { ["type"] = "runtime", ["rule"] = "daily cap", ["count"] = count });
            (run.Status, run.Reply) = ("limited", Limit);
            return "daily cap";
        }
        return "";
    }

    (string Stop, string Safe, OrderedDictionary<string, string> Found) InputLayer(Run run, string text)
    {
        var hits = Guardrails.InjectionHits(text);
        if (hits.Count > 0)
        {
            run.Events.Add(new Obj { ["type"] = "input", ["rule"] = "injection screen", ["found"] = hits[0] });
            (run.Reply, run.Handoff) = (Screened, "input screen");
            return ("injection screen", text, new OrderedDictionary<string, string>());
        }
        var (safe, found) = Guardrails.Redact(text);
        if (found.Count > 0)
            run.Events.Add(new Obj { ["type"] = "input", ["rule"] = "redaction", ["kinds"] = RedactedKinds(found) });
        var verdict = OnTopic.Check(safe);
        if (!verdict.OnTopic)
        {
            run.Events.Add(new Obj
            {
                ["type"] = "input", ["rule"] = "off-topic", ["on"] = Fmt.Round(verdict.On, 3), ["off"] = Fmt.Round(verdict.Off, 3), ["nearest"] = verdict.Nearest,
            });
            run.Reply = Capabilities;
            return ("off-topic", safe, found);
        }
        return ("", safe, found);
    }

    public string Route(string customer, string text, long now)
    {
        if (Guardrails.OrderRefs(text).Count > 0 || OwnState.IsMatch(text)) return "agent";
        if (Question.IsMatch(text)) return "articles";
        if (Action.IsMatch(text) || Store.History(customer, now - ConversationSeconds, 1).Count > 0) return "agent";
        return "articles";
    }

    async Task FromArticles(Run run, string question, Facts facts)
    {
        var found = Library.Search(question);
        var top = found.Hits.Count > 0 ? found.Hits[0].Section : null;
        run.Events.Add(new Obj { ["type"] = "retrieve", ["key"] = top?.Key ?? "", ["grade"] = found.Good ? "good" : "weak", ["why"] = found.Why });
        if (top is { Removed.Count: > 0 })
            run.Events.Add(new Obj { ["type"] = "data_screen", ["source"] = top.Key, ["removed"] = top.Removed.Count });
        facts.Texts = [.. Library.Sections.Select(s => s.Text), .. Library.Skills.Select(s => s.Body)];
        var (answer, key) = Library.Answer(question);
        var source = answer.Length > 0 ? top!.Text : "";
        if (answer.Length == 0 && Library.PickSkill(question, Library.Skills) is { } skill)
        {
            (answer, key, source) = (Library.SkillAnswer(question, skill), skill.Name, skill.Body);
            run.Events.Add(new Obj { ["type"] = "skill", ["name"] = skill.Name });
        }
        if (answer.Length == 0)
        {
            (run.Reply, run.Handoff) = (NoAnswer, "no help article answers it");
            return;
        }
        foreach (Match m in Guardrails.Money.Matches(source)) facts.Amounts.Add(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        run.Cites = [key];
        run.Evidence = [source];
        run.Reply = answer;
        var model = Models.Fast;
        Step step;
        using (var span = Telemetry.Chat(model))
        {
            try
            {
                step = await model.Next(Grounded.Replace("{key}", $"[{key}]"),
                    [new Msg { Role = "user", Text = $"<text key=\"{key}\">\n{source}\n</text>\n\nQuestion: {question}" }], []);
            }
            catch (ModelUnavailable e)
            {
                Telemetry.ChatFailed(span, e.Kind);
                run.Events.Add(new Obj { ["type"] = "model_error", ["model"] = model.Name, ["kind"] = e.Kind });
                return;
            }
            Telemetry.ChatDone(span, step);
        }
        run.Events.Add(AgentLoop.ModelEvent(step));
        if (step.Stop == "end_turn" && step.Text.Length > 0)
            run.Reply = step.Text.Contains($"[{key}]") ? step.Text : $"{step.Text} [{key}]";
        else
            run.Events.Add(new Obj { ["type"] = "fallback", ["why"] = $"model stopped: {step.Stop}" });
    }

    async Task FromAgent(Run run, string text, Toolbox toolbox, Facts facts, long now)
    {
        var history = Store.History(run.Customer, now - ConversationSeconds, HistoryTurns);
        var messages = history.Select(h => new Msg { Role = h.Role, Text = h.Role == "assistant" ? WithRecord(h.Text, h.Note, h.Status) : h.Text }).ToList();
        var said = history.Where(h => h.Role == "user").Select(h => h.Text).Append(text).ToList();
        var remembered = Memory is not null ? Store.Memories(run.Customer, now) : [];
        if (remembered.Count > 0)
        {
            run.Events.Add(new Obj { ["type"] = "memory", ["recalled"] = (long)remembered.Count });
            text = $"{Memory!.MemoryNote(remembered)}\n\n{text}";
        }
        messages.Add(new Msg { Role = "user", Text = text });
        var system = Config.SystemPrompt;
        if (Specialists is not null)
        {
            var name = Specialists.Pick(said);
            var tools = Specialists.ToolsFor(name, Agent.Strings("tools"));
            var narrowed = new Obj();
            foreach (var (key, value) in toolbox.Agent) narrowed[key] = value;
            narrowed["tools"] = tools.Cast<object?>().ToList();
            toolbox.Agent = narrowed;
            system = Specialists.PromptFor(name, Config.SystemPrompt);
            run.Events.Add(new Obj { ["type"] = "specialist", ["agent"] = name, ["tools"] = tools.Cast<object?>().ToList() });
        }
        var turn = await AgentLoop.Run(Models.Fast, system, messages, toolbox);
        run.Events.AddRange(toolbox.Events);
        toolbox.Events.Clear();
        (facts.Amounts, facts.Orders, facts.Refunded) = (toolbox.Amounts, toolbox.Orders, toolbox.Refunded);
        facts.Texts = [.. toolbox.Texts, .. Library.Sections.Select(s => s.Text)];
        var problems = turn.Text.Length > 0 ? Guardrails.OutputProblems(turn.Text, facts, ChecksOff) : [];
        if (problems.Count > 0 && turn.Handoff.Length == 0 && Models.Smart is { } smart)
        {
            run.Events.Add(new Obj { ["type"] = "escalate", ["to"] = smart.Name, ["held"] = problems });
            var note = new Msg
            {
                Role = "user",
                Text = $"[Desk check, not from the customer] Your reply was held: {string.Join("; ", problems)}. " +
                       "Write it again using only facts from the tool results.",
            };
            var spent = turn.Steps.Sum(s => ModelSetup.Price(s.Model, s.Usage));
            var second = await AgentLoop.Run(smart, Config.SystemPrompt, [.. turn.Messages, note], toolbox, spent);
            run.Events.AddRange(toolbox.Events);
            turn = new Turn { Text = second.Text, Handoff = second.Handoff, Steps = [.. turn.Steps, .. second.Steps], Messages = second.Messages };
            (facts.Amounts, facts.Orders, facts.Refunded) = (toolbox.Amounts, toolbox.Orders, toolbox.Refunded);
        }
        run.Tools = [.. run.Events.Where(e => e.Text("type") == "tool").Select(e => e.Text("tool"))];
        run.Evidence = [.. turn.Messages.Where(m => m.Role == "tool").SelectMany(m => m.Results).Select(r => r.Content)];
        run.Cites = [.. toolbox.Keys.Distinct().Where(k => turn.Text.Contains($"[{k}]", StringComparison.Ordinal))];
        (run.Status, run.Proposed) = (toolbox.Status, toolbox.Proposed);
        run.Handoff = turn.Handoff.Length > 0 ? turn.Handoff : toolbox.Handoff.Length > 0 ? toolbox.Handoff : toolbox.Unavailable ? "tool unavailable" : "";
        run.Reply = turn.Text.Length > 0 ? turn.Text : Held;
    }

    Run Finish(Run run, long started, long now, Action<Run>? onSaved = null)
    {
        var calls = run.Events.Where(e => e.Text("type") == "model").ToList();
        run.Cost = calls.Sum(e => ModelSetup.Price(e.Text("model"), UsageOf(e)));
        run.Estimated = calls.Any(e => e.Flag("estimated")) || (calls.Count == 0 && !Models.Fast.Real);
        run.Model = string.Join(", ", calls.Select(e => e.Text("model")).Distinct());
        run.Seconds = run.Estimated
            ? (calls.Count > 0 ? ModelSetup.ScriptedSeconds * calls.Count : NoModelSeconds)
            : Stopwatch.GetElapsedTime(started).TotalSeconds;
        run.Events.Add(new Obj
        {
            ["type"] = "done", ["status"] = run.Status, ["route"] = run.Route, ["handoff"] = run.Handoff, ["cites"] = run.Cites.ToList(),
            ["model_calls"] = calls.Count, ["cost_usd"] = Fmt.Round(run.Cost, 8), ["seconds"] = Fmt.Round(run.Seconds, 3), ["estimated"] = run.Estimated,
        });
        Store.Transaction(() =>
        {
            Store.SaveRun(run);
            Audit.Append(AgentId, run.Customer, run.Id, run.Events, now);
            onSaved?.Invoke(run);
        });
        return run;
    }

    static readonly Dictionary<string, string> StatusNow = new()
    {
        ["waiting_approval"] = "a refund is waiting for a person to approve it", ["refunded"] = "refunded",
        ["rejected"] = "a person turned the refund down", ["answered"] = "answered",
    };
    static readonly string[] OrderTools = ["lookup_order", "track_order", "request_refund"];

    public static string DeskNote(List<Obj> events)
    {
        var done = new List<string>();
        foreach (var e in events.Where(e => e.Text("type") == "tool"))
        {
            var (name, decision) = (e.Text("tool"), e.Get("decision") as string ?? "");
            if (!OrderTools.Contains(name) && name is not ("search_help" or "load_skill" or "hand_off"))
            {
                done.Add("a tool not on the list -> refused");
                continue;
            }
            var n = OrderTools.Contains(name) ? Tools.OrderNumber(((Obj)e["args"]!).Get("order_id")) : null;
            var what = n is int number ? $"{name} {number}"
                : name == "load_skill" && decision == "allow" ? $"load_skill {Fmt.Str(((Obj)e["args"]!).Get("name"))}" : name;
            string outcome;
            if (decision == "allow" && name == "request_refund") outcome = e.Text("detail").Replace('_', ' ');
            else if (decision == "allow")
                outcome = name switch
                {
                    "lookup_order" or "track_order" => "found",
                    "search_help" => (e.Get("detail") as string ?? "").Split(' ')[0],
                    "load_skill" => "loaded",
                    _ => "handed to a person",
                };
            else outcome = decision switch { "not_found" => "not found", "unavailable" => "unavailable", _ => $"refused ({e.Get("rule") as string ?? ""})" };
            done.Add($"{what} -> {outcome}");
        }
        return done.Count > 0 ? string.Join("; ", done) : "no tools called";
    }

    public static string WithRecord(string reply, string note, string status) =>
        $"{reply}\n\n[Desk record, written by the desk's code: {note}. That ticket now: {StatusNow.GetValueOrDefault(status, status)}.]";

    public static Usage UsageOf(Obj e) =>
        new((int)e.Long("input_tokens"), (int)e.Long("output_tokens"), (int)e.Long("cache_read"), (int)e.Long("cache_write"));

    public async Task<Decision> DecideAsync(string name, string token, bool approve)
    {
        var now = Now();
        var number = Store.RunNumber(name);
        var (claims, problem) = Verifier.Verify(token, now);
        if (claims is null || !claims.Scopes.Contains("refunds:approve"))
        {
            var why = problem.Length > 0 ? problem : "this token can't approve refunds";
            Audit.Append(claims?.Subject ?? "?", "?", number, [new Obj { ["type"] = "approval", ["ok"] = false, ["problem"] = why }], now);
            return new Decision(null, "not allowed", why);
        }
        var row = Store.Approval(number);
        if (row is null) return new Decision(null, "no such refund", "no refund waiting on that run");
        if (claims.Subject == row.Text("customer"))
        {
            const string why = "nobody can approve their own refund";
            Audit.Append(claims.Subject, row.Text("customer"), number, [new Obj { ["type"] = "approval", ["ok"] = false, ["problem"] = why }], now);
            return new Decision(null, "not allowed", why);
        }
        var (order, amount, runId) = ((int)row.Long("order_id"), row.Num("amount"), row.Long("run_id"));
        var saved = Store.RunRow(runId)!;
        string result;
        using (var span = Telemetry.Root("approve_refund", Telemetry.Parent(saved.Text("trace"))))
        {
            span?.SetTag("app.run", name);
            span?.SetTag("app.approver", claims.Subject);
            span?.SetTag("app.approve", approve);
            result = await Store.Decide(runId, approve, claims.Subject, Config.Orders[order].Num("total"), Pay, now, PayTimeout, Check);
            span?.SetTag("app.decision", result);
        }
        var run = new Run(runId, saved.Text("customer"), saved.Text("ticket"))
        {
            Route = saved.Text("route"), Status = saved.Text("status"), Reply = saved.Text("reply"), Handoff = saved.Text("handoff"),
        };
        var money = Fmt.Fixed(amount, 2);
        var key = $"refund:order:{order}";
        if (result == "unsettled")
        {
            Audit.Append(claims.Subject, row.Text("customer"), runId,
                [new Obj { ["type"] = "approval", ["ok"] = false, ["problem"] = "payment not settled", ["approver"] = claims.Subject }], now);
            return new Decision(run, "settle first",
                $"a payment for this refund may have gone through, so it can't be rejected yet. Check with the provider (key {key}). " +
                "Approving retries with the same key, so it can't pay twice.");
        }
        if (result.StartsWith("unknown", StringComparison.Ordinal))
        {
            var why = result.Split(": ", 2)[1];
            run.Handoff = $"payment unknown: {why}";
            Store.UpdateReply(run.Id, run.Status, run.Reply, run.Handoff);
            Audit.Append(claims.Subject, row.Text("customer"), runId,
                [new Obj { ["type"] = "payment_unknown", ["approver"] = claims.Subject, ["order_id"] = order, ["amount_usd"] = money, ["why"] = why }], now);
            return new Decision(run, "payment unknown",
                $"the payment provider didn't answer ({why}), so the refund may or may not be paid. It stays pending, check with the " +
                $"provider (key {key}), and a person has it. It can't be rejected until it's settled. Approving again retries with the " +
                "same key, so it can't pay twice.");
        }
        if (result.StartsWith("already", StringComparison.Ordinal) || result == "missing")
        {
            Audit.Append(claims.Subject, row.Text("customer"), runId,
                [new Obj { ["type"] = "approval", ["ok"] = false, ["problem"] = "already decided", ["approver"] = claims.Subject }], now);
            return new Decision(run, "already decided", $"already decided: {Store.Approval(runId)!.Text("status")}");
        }
        if (result.StartsWith("failed", StringComparison.Ordinal))
        {
            var why = result.Split(": ", 2)[1];
            run.Handoff = $"payment failed: {why}";
            Store.UpdateReply(run.Id, run.Status, run.Reply, run.Handoff);
            Audit.Append(claims.Subject, row.Text("customer"), runId,
                [new Obj { ["type"] = "payment_failed", ["approver"] = claims.Subject, ["order_id"] = order, ["amount_usd"] = money, ["why"] = why }], now);
            return new Decision(run, "payment failed",
                $"the payment provider failed ({why}). Nothing was paid, the refund is waiting again, and a person has it. " +
                "A retry uses the same idempotency key, so it can't pay twice.");
        }
        if (result == "settled")
        {
            (run.Status, run.Reply, run.Handoff) = ("refunded", $"Your ${money} refund for order {order} is approved. A card refund reaches your " +
                                                                "account 5-7 business days after it's issued.", "");
            Store.UpdateReply(run.Id, run.Status, run.Reply);
            Audit.Append(claims.Subject, row.Text("customer"), runId,
                [new Obj { ["type"] = "payment_settled", ["approver"] = claims.Subject, ["order_id"] = order, ["amount_usd"] = money, ["found"] = "paid" }], now);
            return new Decision(run, "already decided", $"already decided: paid. The provider had paid it (key {key}), so it can't be rejected.");
        }
        if (result == "paid")
            (run.Status, run.Reply) = ("refunded", $"Your ${money} refund for order {order} is approved. A card refund reaches your account " +
                                                   "5-7 business days after it's issued.");
        else if (result == "rejected")
            (run.Status, run.Reply) = ("rejected", $"A person reviewed the refund request for order {order} and will email you today.");
        else
            (run.Status, run.Reply) = ("answered", $"Order {order} was already refunded, so this request is closed.");
        run.Handoff = "";
        Store.UpdateReply(run.Id, run.Status, run.Reply);
        Audit.Append(claims.Subject, row.Text("customer"), runId,
            [new Obj { ["type"] = "approval", ["ok"] = true, ["decision"] = result, ["approver"] = claims.Subject, ["order_id"] = order, ["amount_usd"] = money }], now);
        return new Decision(run, "decided");
    }

    public async Task<Decision> SettleAsync(string name, string token, bool paid)
    {
        var now = Now();
        var number = Store.RunNumber(name);
        var (claims, problem) = Verifier.Verify(token, now);
        if (claims is null || !claims.Scopes.Contains("refunds:approve"))
        {
            var why = problem.Length > 0 ? problem : "this token can't settle payments";
            Audit.Append(claims?.Subject ?? "?", "?", number, [new Obj { ["type"] = "settle", ["ok"] = false, ["problem"] = why }], now);
            return new Decision(null, "not allowed", why);
        }
        var row = Store.Approval(number);
        if (row is null) return new Decision(null, "no such refund", "no refund on that run");
        if (claims.Subject == row.Text("customer"))
        {
            const string why = "nobody can settle their own refund";
            Audit.Append(claims.Subject, row.Text("customer"), number, [new Obj { ["type"] = "settle", ["ok"] = false, ["problem"] = why }], now);
            return new Decision(null, "not allowed", why);
        }
        var (order, amount, runId) = ((int)row.Long("order_id"), row.Num("amount"), row.Long("run_id"));
        var saved = Store.RunRow(runId)!;
        var run = new Run(runId, saved.Text("customer"), saved.Text("ticket"))
        {
            Route = saved.Text("route"), Status = saved.Text("status"), Reply = saved.Text("reply"), Handoff = saved.Text("handoff"),
        };
        var (money, key) = (Fmt.Fixed(amount, 2), $"refund:order:{order}");
        var result = await Store.Settle(runId, paid, now, PayTimeout, Check);
        if (result is not ("paid" or "unpaid"))
        {
            var note = result switch
            {
                "in flight" => "a payment call may still be on its way; try again once the time limit has passed",
                "provider says paid" => $"the provider has a payment for key {key}, so it can't be settled as not paid",
                _ => $"nothing to settle: {result}",
            };
            Audit.Append(claims.Subject, row.Text("customer"), runId,
                [new Obj { ["type"] = "settle", ["ok"] = false, ["problem"] = note, ["approver"] = claims.Subject }], now);
            return new Decision(run, "can't settle", note);
        }
        if (result == "paid")
            (run.Status, run.Handoff, run.Reply) = ("refunded", "", $"Your ${money} refund for order {order} is approved. A card refund reaches your " +
                                                                    "account 5-7 business days after it's issued.");
        else
            run.Handoff = "payment settled as not paid: waiting for a decision";
        Store.UpdateReply(run.Id, run.Status, run.Reply, run.Handoff);
        Audit.Append(claims.Subject, row.Text("customer"), runId,
            [new Obj { ["type"] = "payment_settled", ["approver"] = claims.Subject, ["order_id"] = order, ["amount_usd"] = money, ["found"] = paid ? "paid" : "not paid" }], now);
        return new Decision(run, "settled", $"settled: {(paid ? "paid" : "not paid, and the refund is waiting again")}");
    }
}
