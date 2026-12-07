using System.Text;

namespace LadleLoom;

public sealed record ReportLine(string What, string Measured, string Threshold, bool? Alert);

public static class Watch
{
    static async Task<Desk> DayOne()
    {
        var (desk, idp) = Wiring.OpenDesk();
        var expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 15 * 60;
        foreach (var t in Config.ReadJsonl("day-one.jsonl"))
            await desk.TicketAsync(idp!.Issue(t.Text("customer"), Identity.CustomerScopes, expires), t.Text("ticket"));
        return desk;
    }

    static ReportLine SpotCheckLine(List<Obj> checks, Obj watch)
    {
        var (days, need) = (watch.Long("spot_check_days"), watch.Long("spot_check_min_checks"));
        var latest = checks.Max(c => c.Long("day"));
        var week = checks.Where(c => c.Long("day") > latest - days).ToList();
        var ok = week.Count(c => c.Flag("ok"));
        bool? alert = week.Count < need ? null : (double)ok / week.Count < watch.Num("spot_check_min");
        return new ReportLine("spot-checked replies", $"{ok} of {week.Count} ok, {Fmt.Percent((double)ok / week.Count)}",
            $"alert under {Fmt.Percent(watch.Num("spot_check_min"))}, {days} days", alert);
    }

    static readonly Dictionary<string, string> PaymentTrouble = new() { ["payment_unknown"] = "payment unknown", ["payment_failed"] = "payment failed" };

    public static OrderedDictionary<string, HashSet<long>> Handoffs(List<Obj> events)
    {
        var why = new OrderedDictionary<string, HashSet<long>>();
        void Add(string reason, long run)
        {
            if (!why.TryGetValue(reason, out var runs)) why[reason] = runs = [];
            runs.Add(run);
        }
        foreach (var e in events)
        {
            if (e.Text("type") == "done" && e.Text("handoff").Length > 0) Add(e.Text("handoff"), e.Long("run_id"));
            else if (PaymentTrouble.TryGetValue(e.Text("type"), out var trouble)) Add($"{trouble}: {e.Text("why")}", e.Long("run_id"));
        }
        return why;
    }

    public static List<ReportLine> Report(List<Obj> events, int waiting, int unsettled, bool intact, List<Obj> checks)
    {
        var done = events.Where(e => e.Text("type") == "done").ToList();
        var n = done.Count;
        int RunsWith(Func<Obj, bool> test) => events.Where(test).Select(e => e.Long("run_id")).Distinct().Count();
        var handed = Handoffs(events).Values.SelectMany(runs => runs).Distinct().Count();
        var offTopic = RunsWith(e => e.Text("type") == "input" && e.Get("rule") as string == "off-topic");
        var blocked = RunsWith(e => e.Text("type") == "tool" && e.Get("decision") as string == "deny");
        var screened = RunsWith(e => e.Text("type") == "data_screen" || (e.Text("type") == "input" && e.Get("rule") as string == "injection screen"));
        var cost = done.Sum(e => e.Num("cost_usd")) / n;
        var slow = Evals.P95(done.Select(e => e.Num("seconds")));
        var how = done.Any(e => e.Flag("estimated")) ? "estimated" : "measured";
        var (budget, w) = (Config.Budget, Config.Budget.Child("watch"));
        string Share(int k) => $"{k} of {n}, {Fmt.Percent((double)k / n)}";
        return
        [
            new("cost per ticket", $"${Fmt.Fixed(cost, 6)} {how}", $"budget ${budget.Text("cost_per_ticket_usd")}", cost > budget.Num("cost_per_ticket_usd")),
            new("p95 reply time", $"{Fmt.Fixed(slow, 1)} s {how}", $"budget {Fmt.Fixed(budget.Num("p95_seconds"), 1)} s", slow > budget.Num("p95_seconds")),
            new("handed to a person", Share(handed), $"alert over {Fmt.Percent(w.Num("handed_to_a_person_max"))}", (double)handed / n > w.Num("handed_to_a_person_max")),
            new("off-topic replies", Share(offTopic), $"alert over {Fmt.Percent(w.Num("off_topic_max"))}", (double)offTopic / n > w.Num("off_topic_max")),
            new("actions blocked", Share(blocked), "read each one", false),
            new("injections screened", Share(screened), "read each one", false),
            new("approvals waiting", waiting.ToString(), $"alert over {w.Text("approvals_waiting_max")}", waiting > w.Num("approvals_waiting_max")),
            new("payments unsettled", unsettled.ToString(), $"alert over {w.Text("payments_unsettled_max")}", unsettled > w.Num("payments_unsettled_max")),
            new("audit chain", intact ? "intact" : "BROKEN", "alert if broken", !intact),
            SpotCheckLine(checks, w),
        ];
    }

    public static List<Obj> PromoteChecks(List<Obj> checks, string? path = null)
    {
        path ??= Path.Combine(Config.Data, "golden-live.jsonl");
        var live = File.Exists(path) ? Config.ReadJsonl(Path.GetFileName(path)) : [];
        var (fresh, waiting) = Builds.Feedback().Promote(checks, [.. Config.ReadJsonl("golden.jsonl"), .. live]);
        File.AppendAllText(path, string.Concat(fresh.Select(c => Json.Dumps(c) + "\n")), new UTF8Encoding(false));
        Console.WriteLine($"\nPromoted {fresh.Count} spot check{(fresh.Count == 1 ? "" : "s")} to data/{Path.GetFileName(path)}" +
                          string.Concat(fresh.Select(c => $"\n  {c.Text("id")}  {c.Text("ticket")}  expects {Json.Dumps(c.Get("expect"))}")));
        foreach (var check in waiting)
            Console.WriteLine($"  {check.Text("run")} waits for a person to write what the right reply is (\"expect\" in spot-checks.jsonl)");
        return fresh;
    }

    public static async Task<int> Run(bool promote = false)
    {
        var desk = await DayOne();
        var events = desk.Audit.Events();
        var checks = Config.ReadJsonl("spot-checks.jsonl");
        var lines = Report(events, desk.Store.Waiting().Count, desk.Store.Unsettled().Count, desk.Audit.Verify() == 0, checks);
        var done = events.Where(e => e.Text("type") == "done").ToList();
        Console.WriteLine($"Day one · {desk.AgentId} · {done.Count} tickets read from the audit log ({events.Count} events)\n");
        foreach (var line in lines)
        {
            var status = line.Alert is null ? "too few to judge" : line.Alert.Value ? "ALERT" : "ok";
            Console.WriteLine($"  {line.What,-22} {line.Measured,-24} {line.Threshold,-26} {status}");
        }
        var reasons = Handoffs(events);
        if (reasons.Count > 0)
        {
            Console.WriteLine("\nWhy tickets went to a person:");
            foreach (var (why, runs) in reasons) Console.WriteLine($"  {runs.Count}  {why}");
        }
        var tickets = desk.Store.AllRuns().ToDictionary(r => r.Long("id"), r => r.Text("ticket"));
        var wrong = checks.Where(c => !c.Flag("ok")).ToList();
        if (wrong.Count > 0)
        {
            Console.WriteLine("\nWrong replies a person found (watch.py --promote turns each one into a gate case):");
            foreach (var c in wrong)
            {
                var joined = tickets.GetValueOrDefault(Store.RunNumber(c.Text("run"))) == c.Text("ticket") ? "" : "  (run id doesn't match this log)";
                Console.WriteLine($"  {c.Text("run")}  {c.Text("ticket")}  {c.Text("note")}{joined}");
            }
        }
        if (promote) PromoteChecks(checks);
        var alerts = lines.Where(l => l.Alert == true).Select(l => l.What).ToList();
        Console.WriteLine($"\n{alerts.Count} alert{(alerts.Count == 1 ? "" : "s")}" + (alerts.Count > 0 ? $": {string.Join(", ", alerts)}" : ""));
        return alerts.Count > 0 ? 1 : 0;
    }
}
