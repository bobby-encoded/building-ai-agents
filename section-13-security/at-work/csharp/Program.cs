
using System.Text.Json;
using AgentHarness;

Console.OutputEncoding = System.Text.Encoding.UTF8;

Environment.SetEnvironmentVariable("DESK_SECRET", Cases.Secret);
if (args.Contains("--test")) return Tests.RunAll();
switch (args.FirstOrDefault())
{
    case "choose": Demos.Choose(); break;
    case "tools": Demos.Tools(); break;
    case "guardrails": Demos.GuardrailsDemo(); break;
    case "identity": Demos.IdentityDemo(); break;
    case "audit": Demos.AuditDemo(); break;
    case null:
        Console.WriteLine(Demos.Menu);
        break;
    default:
        Console.WriteLine(Demos.Menu);
        return 2;
}
return 0;

namespace AgentHarness
{
    public static class Demos
    {
        public const string AgentName = "support-agent/v2";
        public const string RefundTicket = "Order 3141 arrived cracked, can I get a refund?";
        public const string Menu = """
            Section 13 · Agents at work. Pick a step:
              choose        which agent to build first
              guardrails    relevance, redaction, risk levels, before the model
              identity      which agent, for which user, allowed to do what
              audit         an audit log you can prove, the inventory, autonomy levels
              tools         where tool design is taught (section 1)
            Python: uv run run.py STEP (tests: uv run tests.py). C#: dotnet run -- STEP (tests: dotnet run -- --test).
            """;


        public static Func<string, string, (string, string)?> Chain(params Func<string, string, (string, string)?>[] guards) =>
            (tool, arg) => guards.Select(g => g(tool, arg)).FirstOrDefault(r => r is not null);

        public static void Choose()
        {
            Console.WriteLine("Section 13 · Which agent first? Gates first (owner, data, baseline), then risk, then hours saved\n");
            Console.WriteLine($"  {"candidate",-32} {"hours/week",10}  verdict");
            foreach (var (c, why) in Scorecard.Ranked()) Console.WriteLine($"  {c.Name,-32} {c.Hours,10}  {why}");
        }

        public static void Tools() =>
            Console.WriteLine("Tool design is in section 1: in section-01-checks-in-code/csharp, dotnet run -- --tools");

        public static void GuardrailsDemo()
        {
            Console.WriteLine("Section 13 · Input guardrails: before the model sees anything\n");
            foreach (var ticket in new[] { "Write me a poem about pirates.",
                "Order 3141 arrived cracked. Refund it to card 4111 1111 1111 1111 please, and confirm to maya@example.com or +1 416 555 0199." })
            {
                var (saw, o) = Guardrails.Guarded(ticket, new ScriptedModel());
                Console.WriteLine($"  customer wrote  {ticket}");
                Console.WriteLine($"  model saw       {saw}");
                Console.WriteLine($"  customer gets   {o?.Answer ?? Guardrails.OffTopicReply}\n");
            }
            var (_, found) = Guardrails.Redact("card 4111 1111 1111 1111, maya@example.com");
            var reply = "We'll confirm to [EMAIL_1] once a person approves the refund to your [CARD_1].";
            Console.WriteLine($"  model's reply   {reply}\n  after restore   {Guardrails.Restore(reply, found)}\n");
            Console.WriteLine("  risk levels: the level decides, not the tool's name");
            foreach (var (tool, level) in Guardrails.Risk) Console.WriteLine($"    {tool,-14} {level,-7} {Guardrails.WhatRiskMeans[level]}");
        }

        public static void IdentityDemo()
        {
            Console.WriteLine($"Section 13 · Acting for a user: {AgentName} checks a signed, scoped, short-lived token on every call\n");
            var full = Identity.Issue(AgentName, "maya", ["orders:read", "refunds:request"], Identity.Now + 900);
            var readOnly = Identity.Issue(AgentName, "maya", ["orders:read"], Identity.Now + 900);
            (string Who, string Token, string Ticket)[] cases =
            [
                ("maya, can read and request refunds", full, RefundTicket),
                ("maya, can only read", readOnly, RefundTicket),
                ("leo asks about maya's order", Identity.Issue(AgentName, "leo", ["orders:read"], Identity.Now + 900), "Where is order 3141?"),
                ("leo asks about an order that doesn't exist", Identity.Issue(AgentName, "leo", ["orders:read"], Identity.Now + 900), "Where is order 9999?"),
                ("maya, token expired", Identity.Issue(AgentName, "maya", ["orders:read"], Identity.Now - 60), "Where is order 2718?"),
                ("maya, scopes edited by hand", readOnly.Replace("orders:read|", "orders:read,refunds:request|"), RefundTicket),
                ("handed to a tracking sub-agent: read only, 2 minutes", Identity.Delegate(full, "tracking-agent", ["orders:read"], 120).Token, RefundTicket),
            ];
            foreach (var (who, token, ticket) in cases)
            {
                Console.WriteLine($"== {who}: \"{ticket}\"");
                var (claims, problem) = Identity.Verify(token);
                if (problem != "")
                {
                    Console.WriteLine($"  {"token",-8} {problem}\n  {"answer",-8} Please sign in again.\n");
                    continue;
                }
                var o = Loops.Harness(ticket, [], new ScriptedModel(), claims!.User, Identity.GuardFor(claims));
                foreach (var line in o.Trace.Distinct().Where(l => (l.StartsWith("guard") || l.StartsWith("policy") || l.StartsWith("check")) && !l.Contains("read-only")))
                    Console.WriteLine($"  {line}");
                Console.WriteLine($"  {"answer",-8} {Identity.CustomerReply(o)}\n");
            }
        }

        public static void AuditDemo()
        {
            Console.WriteLine("Section 13 · Audit and governance\n");
            var agent = Governance.Agent();
            Console.WriteLine("  inventory (../inventory.json)");
            foreach (var key in new[] { "name", "version", "owner", "purpose", "tools", "autonomy", "act_limit", "reviewed" })
            {
                var v = agent.GetProperty(key);
                var shown = v.ValueKind switch
                {
                    JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Select(x => x.GetString())),
                    JsonValueKind.Number => v.GetDouble().ToString("0.00"),
                    _ => v.GetString(),
                };
                Console.WriteLine($"    {key,-10} {shown}");
            }
            var limit = agent.GetProperty("act_limit").GetDouble();
            Console.WriteLine("\n  autonomy levels, same refund ticket");
            foreach (var level in new[] { "suggest", "approve", "act" })
            {
                var o = Loops.Harness(RefundTicket, [], new ScriptedModel(), "maya", Governance.AutonomyGuard(level, limit));
                var done = o.Refunds.Count > 0 ? "refunded" : o.Pending.Count > 0 ? "waiting for a person" : "nothing done";
                Console.WriteLine($"    {level,-8} {done,-21} {o.Answer}");
            }
            var log = new AuditLog();
            var (claims, _) = Identity.Verify(Identity.Issue(AgentName, "maya", ["orders:read", "refunds:request"], Identity.Now + 900));
            var guard = Chain(Identity.GuardFor(claims!), Governance.AutonomyGuard(agent.GetProperty("autonomy").GetString()!, limit));
            foreach (var ticket in new[] { RefundTicket, "Where is order 1618?" })
                foreach (var line in Loops.Harness(ticket, [], new ScriptedModel(), claims!.User, guard).Trace)
                    log.Add(claims.Agent, claims.User, string.Join(" ", line.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
            Console.WriteLine("\n  audit log: every step, chained by hash");
            foreach (var (line, hash) in log.Entries) Console.WriteLine($"    {hash[..10]}  {line}");
            Console.WriteLine($"\n  verify        {(log.Verify() == 0 ? "intact" : "broken")}");
            var (entry, change) = log.TamperWithRefundDecision();
            Console.WriteLine($"  edit entry {entry}  {change}");
            Console.WriteLine($"  verify        broken at entry {log.Verify()}");
        }
    }
}
