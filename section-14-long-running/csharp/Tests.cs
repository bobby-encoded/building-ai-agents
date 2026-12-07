
namespace AgentHarness;

public static class Tests
{
    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception($"failed: {what}");
    }

    static void InTemp(Action<string> body)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try { body(folder); }
        finally { Directory.Delete(folder, recursive: true); }
    }

    public static int RunAll()
    {
        var tests = new (string Name, System.Action Run)[]
        {
            ("test_a_spend_cap_429_is_never_retried", () =>
            {
                const long cap = 300_000_000;
                var naive = SaleDay.Simulate(SaleDay.After with { SpendCapAt = cap });
                var stop = SaleDay.Simulate(SaleDay.After with { SpendCapAt = cap, StopOnCap = true });
                Check(naive.RetriesAfterCap > 0 && naive.FailedCount() > 100, "naive retries the cap");
                Check(stop.RetriesAfterCap == 0 && stop.FailedCount() == 0 && stop.WaitingCount() > 100, "never retried");
            }),
            ("test_cached_reads_raise_throughput_only_where_they_dont_count", () =>
            {
                var r = SaleDay.CacheRows.Select(row => SaleDay.Simulate(row.Setup)).ToArray();
                var (none, blind, aware, counted) = (r[0], r[1], r[2], r[3]);
                Check(aware.BusiestTen > none.BusiestTen && none.BusiestTen == blind.BusiestTen && blind.BusiestTen == counted.BusiestTen, "throughput");
                Check(aware.P95() < none.P95() && counted.CostPerTicket() < none.CostPerTicket(), "p95 and cost");
            }),
            ("test_compound_reliability", () =>
            {
                var lines = SaleDay.Compound();
                Check(lines[0].Contains("0.95") && lines[9].Contains("0.60") && lines[9].Contains("0.975"), "0.95^10 is about 0.60");
            }),
            ("test_context_is_compacted_into_notes", () => InTemp(folder =>
            {
                new Job(folder).Start(LongRun.Backlog);
                var day = LongRun.WorkDay(new Job(folder), 24, _ => { });
                Check(day.Compactions >= 2 && new Job(folder).Notes().Any(n => n.StartsWith("compacted:")), "compacted");
            })),
            ("test_each_fix_moves_its_own_number", () =>
            {
                var r = SaleDay.Rows.Select(row => SaleDay.Simulate(row.Setup)).ToArray();
                var (before, queue, jitter, bucket, fair, route, durable) = (r[0], r[1], r[2], r[3], r[4], r[5], r[6]);
                Check(before.Errors429 > 1000 && before.FailedCount() > 100 && before.P95() == -1, "before");
                Check(before.PeakInFlight > queue.PeakInFlight && queue.PeakInFlight == 2, "queue");
                Check(jitter.Retries * 10 < queue.Retries && jitter.FailedCount() < queue.FailedCount(), "jitter");
                Check(bucket.Errors429 == 0 && bucket.FailedCount() <= 1, "bucket");
                Check(fair.P95("others") * 2 < bucket.P95("others") && fair.P95() > bucket.P95(), "fair");
                Check(before.CostPerTicket() > SaleDay.CostBudget && SaleDay.CostBudget >= route.CostPerTicket()
                      && route.P95() > 0 && route.P95() <= SaleDay.LatencyBudget, "route");
                Check(route.RefundTwice == 1 && durable.RefundTwice == 0, "durable");
            }),
            ("test_crash_at_stops_after_that_ticket_and_the_rerun_resumes", () => InTemp(folder =>
            {
                new Job(folder).Start(LongRun.Backlog);
                try
                {
                    LongRun.WorkDay(new Job(folder), 24, _ => { }, crashAt: 4);
                    throw new Exception("--crash-at 4 didn't stop the run");
                }
                catch (Crash stop) { Check(stop.Message == "crashed after T04 (--crash-at 4)", stop.Message); }
                var job = new Job(folder);
                Check(job.Todo().Take(5).Select(t => t.Done).SequenceEqual([true, true, true, true, false]), "ticked up to T04");
                var lines = new List<string>();
                var again = LongRun.WorkDay(new Job(folder), 24, lines.Add);
                Check(again.Done == 20 && lines[0].StartsWith("T05 ") && again.SkippedRefunds == 7, lines[0]);
                Check(job.Notes().Where(n => n.StartsWith("refund requested")).SequenceEqual(["refund requested: 3141 on T02"]), "one refund");
            })),
            ("test_fixed_plan_fails_and_replanning_finishes", () =>
            {
                Check(!Planner.Run(false, ["payments_api"]).Finished, "fixed fails");
                var done = Planner.Run(true, ["payments_api"]);
                Check(done.Finished && done.Replans == 1 && done.Results["total the refunds"].Contains("ledger export"), "replanned");
            }),
            ("test_no_alternative_hands_the_job_to_a_person_with_the_work_done", () =>
            {
                var o = Planner.Run(true, ["payments_api", "save_report"]);
                Check(!o.Finished && o.Results.Count == 3 && o.Lines[^1].Contains("handed to a person"), "handed over");
            }),
            ("test_sale_day_simulation_is_the_same_every_run", () =>
            {
                Check(SaleDay.Report().SequenceEqual(SaleDay.Report()), "report");
                var (a, b) = (SaleDay.Simulate(SaleDay.After), SaleDay.Simulate(SaleDay.After));
                Check(a.Tickets.Select(t => t.DoneAt).SequenceEqual(b.Tickets.Select(t => t.DoneAt)) && a.Spent == b.Spent, "same");
            }),
            ("test_stepping_up_avoids_the_ramp_limit", () =>
            {
                var burst = SaleDay.Simulate(SaleDay.After with { Ramp = "burst" });
                var stepped = SaleDay.Simulate(SaleDay.After with { Ramp = "stepped" });
                Check(burst.Ramp429 > 0 && stepped.Ramp429 == 0, "ramp");
            }),
            ("test_resume_from_files_finishes_the_backlog_once", () => InTemp(folder =>
            {
                new Job(folder).Start(LongRun.Backlog);
                var first = LongRun.WorkDay(new Job(folder), 10, _ => { });
                var second = LongRun.WorkDay(new Job(folder), 100, _ => { });
                var job = new Job(folder);
                Check(first.Done == 10 && second.Done == 14 && job.Todo().All(t => t.Done), "resumed");
                Check(job.Notes().Where(n => n.StartsWith("refund requested")).SequenceEqual(["refund requested: 3141 on T02"]), "once");
            })),
        };
        foreach (var (name, run) in tests.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            run();
            Console.WriteLine($"✓ {name}");
        }
        Console.WriteLine($"{tests.Length} passed");
        return 0;
    }
}
