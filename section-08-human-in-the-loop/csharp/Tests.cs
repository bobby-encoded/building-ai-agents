
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace DurableAgents;

public static class Tests
{
    static string Cli(string dir, params string[] args)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment["DURABLE_DIR"] = dir;
        start.Environment["ANTHROPIC_API_KEY"] = "";
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    static List<string> Effects(string dir)
    {
        using var conn = new SqliteConnection($"Data Source={Path.Combine(dir, "ledger.sqlite3")};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT action FROM ledger ORDER BY created_at";
        using var r = cmd.ExecuteReader();
        var rows = new List<string>();
        while (r.Read()) rows.Add(r.GetString(0));
        return rows;
    }

    static string FreshDir() => Directory.CreateTempSubdirectory("durable-").FullName;

    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception($"failed: {what}");
    }

    static void Finish(string dir)
    {
        for (var i = 0; i < 5; i++)
            if (Cli(dir, "resume", "t1").Contains("COMPLETED")) return;
        throw new Exception("never completed");
    }

    static void CrashBeforeApprovalThenResume()
    {
        foreach (var tool in new[] { "lookup_order", "get_refund_policy" })
        {
            var dir = FreshDir();
            Cli(dir, "run", "--run-id", "t1", "--crash-in", tool);
            Check(Cli(dir, "resume", "t1").Contains("PARKED"), tool);
            Cli(dir, "approve", "t1");
            Check(Effects(dir).SequenceEqual(["refund", "email"]), $"{tool}: {string.Join(",", Effects(dir))}");
        }
    }

    static void CrashAfterApprovalNeverRefundsTwice()
    {
        foreach (var tool in new[] { "issue_refund", "notify_customer" })
        {
            var dir = FreshDir();
            Cli(dir, "run", "--run-id", "t1");
            Cli(dir, "approve", "t1", "--crash-in", tool);
            Finish(dir);
            Check(Effects(dir).SequenceEqual(["refund", "email"]), $"{tool}: {string.Join(",", Effects(dir))}");
        }
    }

    static void RejectedMeansNoRefund()
    {
        var dir = FreshDir();
        Cli(dir, "run", "--run-id", "t1");
        var output = Cli(dir, "reject", "t1");
        Check(output.Contains("COMPLETED") && Effects(dir).SequenceEqual(["email"]), output);
    }

    static void NoAnswerForThreeDaysTimesOut()
    {
        var dir = FreshDir();
        Cli(dir, "run", "--run-id", "t1");
        Check(Cli(dir, "tick", "--pretend-days", "1").Contains("0 expired"), "nothing expires after one day");
        var output = Cli(dir, "tick", "--pretend-days", "4");
        Check(output.Contains("COMPLETED") && !Effects(dir).Contains("refund"), $"{output} / {string.Join(",", Effects(dir))}");
    }

    static void StatusShowsTheApprovalDeadline()
    {
        var dir = FreshDir();
        Cli(dir, "run", "--run-id", "t1");
        var output = Cli(dir, "status");
        Check(output.Contains("t1") && output.Contains("waiting") && output.Contains("deadline in 3.0 days"), output);
    }

    static void LiveWithoutAKeyStopsBeforeStarting()
    {
        var dir = FreshDir();
        Check(Cli(dir, "run", "--run-id", "t1", "--live").Contains("--live needs ANTHROPIC_API_KEY"), "live without a key");
        Check(!Cli(dir, "status").Contains("t1"), "no run was started");
    }

    static void OnlyEndTurnIsAFinalAnswer()
    {
        Check(Model.StoppedEarly("end_turn") is null && Model.StoppedEarly("tool_use") is null, "end_turn and tool_use carry on");
        foreach (var stop in new[] { "max_tokens", "refusal" })
            Check(Model.StoppedEarly(stop) is string why && why.Contains(stop), stop);
    }

    static void TransientErrorsAreRetried()
    {
        var output = Cli(FreshDir(), "run", "--run-id", "t1", "--flaky");
        Check(output.Contains("retry") && output.Contains("PARKED"), output);
    }

    static void ParkedRunTellsTheCustomerWhatHappensNext() =>
        Check(Cli(FreshDir(), "run", "--run-id", "t1").Contains("customer sees: We've checked your order"), "message");

    static void ApproverSeesTheWholeDecision()
    {
        var dir = FreshDir();
        Cli(dir, "run", "--run-id", "t1");
        var output = Cli(dir, "review", "t1");
        foreach (var line in new[] { "Wants to       refund $64.50 to the original payment method for order 3141  (can't be undone)",
                     "Why            Delivered damaged in transit", "Check          amount equals the order total ✓",
                     "No answer      in 3.0 days it times out" })
            Check(output.Contains(line), $"{line}\n{output}");
    }

    static void CardNumbersNeverReachTheApprover()
    {
        using var input = System.Text.Json.JsonDocument.Parse("{\"order_id\": 3141, \"amount\": 6.45}");
        var card = Desk.ApprovalRequest("t1", "Order 3141 cracked, I paid with 4111 1111 1111 1234", input.RootElement, 2.5);
        Check((string)card["customer_said"] == "Order 3141 cracked, I paid with [card ending 1234]", (string)card["customer_said"]);
        Check(((string)card["check"]).Contains('✗') && ((string)card["on_no_answer"]).StartsWith("in 2.5 days"), "check and deadline");
        Check(((string)card["reason"]).StartsWith("(the agent gave no reason"), "reason");
    }

    static void ASecondDecisionChangesNothing()
    {
        var dir = FreshDir();
        Cli(dir, "run", "--run-id", "t1");
        Cli(dir, "approve", "t1");
        var output = Cli(dir, "reject", "t1");
        Check(output.Contains("already approved by support-lead: nothing changed") && Effects(dir).SequenceEqual(["refund", "email"]), output);
    }

    static void AnEmailThatFailsForGoodGoesToAPerson()
    {
        var dir = FreshDir();
        Cli(dir, "run", "--run-id", "t1");
        var output = Cli(dir, "approve", "t1", "--email-down");
        Check(output.Contains("COMPLETED") && output.Contains("needs a person"), output);
        Check(Effects(dir).SequenceEqual(["refund", "handoff"]), string.Join(",", Effects(dir)));
        var card = Cli(dir, "review", "t1");
        Check(card.Contains("To do          email the customer by hand about RF-3141 ($64.50, order 3141)"), card);
        Cli(dir, "resume", "t1");
        Check(Effects(dir).SequenceEqual(["refund", "handoff"]), "a resume doesn't email or hand off again");
    }

    const string SecondTicket = "Order 3141 came cracked. Sending this again in case the first one got lost.";

    static void TwoTicketsForOneOrderPayOnce()
    {
        var dir = FreshDir();
        Cli(dir, "run", "--run-id", "t1");
        Cli(dir, "approve", "t1");
        Cli(dir, "run", "--run-id", "t2", "--ticket", SecondTicket);
        var output = Cli(dir, "approve", "t2");
        Check(output.Contains("refused refund: order 3141 already refunded under key t1:toolu_03"), output);
        Check(Effects(dir).SequenceEqual(["refund", "email", "email"]), string.Join(",", Effects(dir)));
        using var conn = new SqliteConnection($"Data Source={Path.Combine(dir, "ledger.sqlite3")};Pooling=False");
        conn.Open();
        using var refunds = conn.CreateCommand();
        refunds.CommandText = "SELECT COUNT(*), MIN(order_id), MIN(amount) FROM refunds";
        using (var r = refunds.ExecuteReader())
        {
            r.Read();
            Check(r.GetInt64(0) == 1 && r.GetInt64(1) == 3141 && r.GetDouble(2) == 64.5, "exactly one refund row, for order 3141");
        }
        using var told = conn.CreateCommand();
        told.CommandText = "SELECT detail FROM ledger WHERE run_id = 't2' AND action = 'email'";
        string email = (string)told.ExecuteScalar()!;
        Check(email.StartsWith("Order 3141 is already refunded: $64.50"), email);
    }

    public static Task<int> RunAll()
    {
        (string Name, Action Run)[] tests =
        [
            ("test_a_second_decision_changes_nothing", ASecondDecisionChangesNothing),
            ("test_an_email_that_fails_for_good_goes_to_a_person", AnEmailThatFailsForGoodGoesToAPerson),
            ("test_approver_sees_the_whole_decision", ApproverSeesTheWholeDecision),
            ("test_card_numbers_never_reach_the_approver", CardNumbersNeverReachTheApprover),
            ("test_crash_after_approval_never_refunds_twice", CrashAfterApprovalNeverRefundsTwice),
            ("test_crash_before_approval_then_resume", CrashBeforeApprovalThenResume),
            ("test_live_without_a_key_stops_before_starting", LiveWithoutAKeyStopsBeforeStarting),
            ("test_no_answer_for_three_days_times_out", NoAnswerForThreeDaysTimesOut),
            ("test_only_end_turn_is_a_final_answer", OnlyEndTurnIsAFinalAnswer),
            ("test_parked_run_tells_the_customer_what_happens_next", ParkedRunTellsTheCustomerWhatHappensNext),
            ("test_rejected_means_no_refund", RejectedMeansNoRefund),
            ("test_status_shows_the_approval_deadline", StatusShowsTheApprovalDeadline),
            ("test_transient_errors_are_retried", TransientErrorsAreRetried),
            ("test_two_tickets_for_one_order_pay_once", TwoTicketsForOneOrderPayOnce),
        ];
        foreach (var (name, run) in tests)
        {
            run();
            Console.WriteLine($"✓ {name}");
        }
        Console.WriteLine($"{tests.Length} passed");
        return Task.FromResult(0);
    }
}
