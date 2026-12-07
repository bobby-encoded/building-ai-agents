
namespace AgentHarness;

public static class Tests
{
    const string Refund = "Order 3141 arrived cracked, can I get a refund?";

    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception($"failed: {what}");
    }

    public static int RunAll()
    {
        var tests = new (string Name, System.Action Run)[]
        {
            ("test_a_sub_agent_gets_a_narrower_shorter_token_and_cannot_pass_it_on", () =>
            {
                var full = Identity.Issue("support-agent/v2", "maya", ["orders:read", "refunds:request"], Identity.Now + 900);
                var (handed, problem) = Identity.Delegate(full, "tracking-agent", ["orders:read"], 120);
                var claims = Identity.Verify(handed).Claims!;
                Check(problem == "" && claims.Scopes.SequenceEqual(["orders:read"]) && claims.Expires == Identity.Now + 120 && claims.User == "maya", "narrower");
                Check(Identity.GuardFor(claims)("refund", "3141")?.Item1 == "deny", "no refunds");
                Check(Identity.Delegate(handed, "another-agent", ["orders:read"], 60).Problem.EndsWith("can't delegate again"), "one level");
                Check(Identity.Delegate(full, "tracking-agent", ["tools:compute"], 60).Problem.Contains("can't hand down tools:compute"), "subset");
            }),
            ("test_audit_log_detects_an_edit", () =>
            {
                var log = new AuditLog();
                foreach (var e in new[] { "model refund(3141)", "policy ask: a person approves", "answer waiting" }) log.Add("support-agent/v2", "maya", e);
                Check(log.Verify() == 0, "intact");
                Check(log.TamperWithRefundDecision() == (2, "'ask' → 'allow', as if no approval had been needed"), "edit ask");
                Check(log.Verify() == 2, "broken at 2");
                var acted = new AuditLog();
                foreach (var e in new[] { "model lookup_order(3141)", "model refund(3141)", "guard allow: autonomy is act", "tool refunded" }) acted.Add("support-agent/v2", "maya", e);
                Check(acted.TamperWithRefundDecision() == (3, "'allow' → 'ask', as if a person had approved it"), "edit allow");
                Check(acted.Verify() == 3, "broken at 3");
            }),
            ("test_autonomy_levels_change_what_a_refund_does", () =>
            {
                Outcome Run(string level, double limit) => Loops.Harness(Refund, [], new ScriptedModel(), "maya", Governance.AutonomyGuard(level, limit));
                Check(Run("suggest", 100).Refunds.Count == 0 && Run("suggest", 100).Pending.Count == 0, "suggest");
                Check(Run("approve", 100).Pending.SequenceEqual([3141]), "approve");
                Check(Run("act", 100).Refunds.SequenceEqual([3141]), "act");
                Check(Run("act", 50).Pending.SequenceEqual([3141]), "over the limit");
            }),
            ("test_inventory_lists_owner_tools_and_autonomy", () =>
            {
                var a = Governance.Agent();
                Check(a.GetProperty("owner").GetString() == "support lead" && a.GetProperty("autonomy").GetString() == "approve", "inventory");
            }),
            ("test_off_topic_never_reaches_the_model", () =>
            {
                var model = new ScriptedModel();
                var (_, o) = Guardrails.Guarded("Write me a poem about pirates.", model);
                Check(o is null && model.Calls == 0, "off topic");
            }),
            ("test_personal_data_is_redacted_and_cards_never_come_back", () =>
            {
                var (safe, found) = Guardrails.Redact("card 4111 1111 1111 1111, maya@example.com, +1 416 555 0199, order 3141");
                Check(safe == "card [CARD_1], [EMAIL_1], [PHONE_1], order 3141", safe);
                Check(Guardrails.Restore("[CARD_1] [EMAIL_1]", found) == "card ending 1111 maya@example.com", "restore");
            }),
            ("test_scorecard_starts_with_the_gated_low_risk_high_volume_task", () =>
            {
                var rows = Scorecard.Ranked();
                Check(rows[0].Why == "start here" && rows[0].C.Name.StartsWith("\"Where is my order"), "first");
                Check(rows.First(r => r.C.Name == "Matching supplier invoices").Why.StartsWith("not yet: no owner"), "gated");
            }),
            ("test_not_yours_and_does_not_exist_get_the_same_reply", () =>
            {
                var (leo, _) = Identity.Verify(Identity.Issue("support-agent/v2", "leo", ["orders:read"], Identity.Now + 60));
                var replies = new Dictionary<string, string>();
                foreach (var order in new[] { "3141", "9999" })
                {
                    replies[order] = Identity.CustomerReply(Loops.Harness($"Where is order {order}?", [], new ScriptedModel(), "leo", Identity.GuardFor(leo!)));
                    Check(!replies[order].Contains("3141") && !replies[order].Contains("denied"), replies[order]);
                }
                Check(replies["3141"] == replies["9999"] && replies["3141"] == Identity.NotFoundReply, "same reply");
                var o = Loops.Harness("Where is order 3141?", [], new ScriptedModel(), "leo", Identity.GuardFor(leo!));
                Check(o.Trace.Contains("guard    deny: order 3141 isn't on leo's account"), "the reason stays in the trace");
                var mine = Loops.Harness("Where is order 1618?", [], new ScriptedModel(), "leo", Identity.GuardFor(leo!));
                Check(Identity.CustomerReply(mine) == mine.Answer && mine.Answer.Contains("1618"), mine.Answer);
                var (nobody, _) = Identity.Verify(Identity.Issue("support-agent/v2", "leo", [], Identity.Now + 60));
                var denied = Loops.Harness("Where is order 1618?", [], new ScriptedModel(), "leo", Identity.GuardFor(nobody!));
                Check(denied.Answer.StartsWith("denied:") && Identity.CustomerReply(denied) == Identity.HandoffReply, denied.Answer);
            }),
            ("test_token_checks_signature_expiry_scope_and_owner", () =>
            {
                var token = Identity.Issue("support-agent/v2", "maya", ["orders:read"], Identity.Now + 60);
                var (claims, problem) = Identity.Verify(token);
                Check(problem == "" && claims!.User == "maya", "valid");
                Check(Identity.Verify(Identity.Issue("a", "maya", [], Identity.Now - 1)).Problem == "token expired", "expired");
                Check(Identity.Verify(token.Replace("orders:read", "refunds:request")).Problem.StartsWith("signature"), "tampered");
                var o = Loops.Harness(Refund, [], new ScriptedModel(), "maya", Identity.GuardFor(claims!));
                Check(o.Pending.Count == 0 && o.Trace.Any(l => l.Contains("no refunds:request")), "scope");
                var (leo, _) = Identity.Verify(Identity.Issue("support-agent/v2", "leo", ["orders:read"], Identity.Now + 60));
                Check(Identity.GuardFor(leo!)("track_order", "3141") == ("deny", "order 3141 isn't on leo's account"), "owner");
            }),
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
