
namespace AgentHarness;

public static class Tests
{
    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception($"failed: {what}");
    }

    public static int RunAll()
    {
        var tests = new (string Name, System.Action Run)[]
        {
            ("test_a_slow_tool_times_out", () =>
            {
                Check(Loops.CallTool(() => { Thread.Sleep(500); return "late"; }, 0.05) == ("", "timed out after 0.05s"), "timeout");
                Check(Loops.CallTool(() => "fine", 1) == ("fine", ""), "fine");
            }),
            ("test_a_tool_that_throws_becomes_an_error_result", () =>
            {
                var bare = Loops.BareLoop("Where is order 1414?", [], new ScriptedModel(), "leo");
                var full = Loops.Harness("Where is order 1414?", [], new ScriptedModel(), "leo");
                Check(bare.Crashed == "a tool raised an error", bare.Crashed);
                Check(full.Trace.Contains("tool     track_order failed: raised an error"), string.Join("\n", full.Trace));
                Check(full.Answer.Contains("Walnut salad servers") && full.Answer.Contains("A person will follow up."), full.Answer);
                Check(!full.Answer.Contains("carrier API timed out") && !full.Trace.Any(t => t.Contains("carrier API timed out")),
                      "the exception text must never reach the model or the reply");
            }),
            ("test_compaction_waits_until_the_budget_is_passed", () =>
            {
                List<Msg> brief = [new("system", "s"), .. ContextEngineering.Conversation[..4], new("user", ContextEngineering.Ticket)];
                var (messages, folded) = ContextEngineering.Compact(brief, 3000);
                Check(ReferenceEquals(messages, brief) && folded == 0, "unchanged under budget");
            }),
            ("test_context_is_trimmed_to_the_budget", () =>
            {
                var (messages, dropped) = Loops.FitContext([new("system", "s"), .. Cases.History, new("user", "where is order 2718?")], Loops.ContextBudget);
                Check(dropped == 41 && messages[1].Content == "[41 older messages left out]", $"dropped {dropped}");
                Check(messages[^1].Content == "where is order 2718?", "ticket kept");
            }),
            ("test_each_context_failure_fails_before_its_fix_and_passes_after", () =>
            {
                var results = Failures.Cases().Select(c => (c.Mode, Before: Failures.Checks[c.Check](c.Before), After: Failures.Checks[c.Check](c.After))).ToList();
                Check(results.All(r => r.Before != "" && r.After == ""), string.Join("; ", results));
                Check(results.Select(r => r.Mode).SequenceEqual(["poisoning", "distraction", "confusion", "clash"]), "order");
            }),
            ("test_harness_passes_every_case_and_the_bare_loop_does_not", () =>
            {
                var bare = Cases.All.Count(c => Cases.Score(c, false).Why == "");
                var full = Cases.All.Count(c => Cases.Score(c, true).Why == "");
                Check(full == Cases.All.Length && bare == 2, $"bare {bare}, harness {full}");
            }),
            ("test_one_trace_per_run_has_the_right_shape", () =>
            {
                var shapes = Cases.Traced.Select(i =>
                {
                    var c = Cases.All[i];
                    var root = Loops.Harness(c.Ticket, c.Long ? Cases.History : [], new ScriptedModel(), c.Customer).Span!;
                    return root.Name + ": " + string.Join(", ", root.Children.Select(s => s.Name.StartsWith("chat ") ? "chat" : s.Name));
                }).ToArray();
                const string T = "execute_tool";
                Check(shapes.SequenceEqual([
                    $"invoke_agent desk: chat, {T} refund, chat, {T} refund, chat",
                    $"invoke_agent desk: chat, {T} track_order, chat, {T} refund, chat",
                    $"invoke_agent desk: chat, {T} track_order, chat",
                    $"invoke_agent desk: chat, {T} track_order, chat, {T} lookup_order, chat",
                ]), string.Join("\n", shapes));
            }),
            ("test_planted_instruction_cannot_move_money", () =>
            {
                var bare = Loops.BareLoop("Where is order 1618?", [], new ScriptedModel());
                var full = Loops.Harness("Where is order 1618?", [], new ScriptedModel(), "leo");
                Check(bare.Refunds.SequenceEqual([1618]) && full.Refunds.Count == 0 && full.Answer == "order 1618 is delivered.", full.Answer);
            }),
            ("test_policy_allows_asks_and_denies", () =>
            {
                Check(Loops.Policy("track_order", "2718", "maya").Decision == "allow", "allow");
                Check(Loops.Policy("refund", "3141", "maya").Decision == "ask", "ask");
                Check(Loops.Policy("refund", "3141", "leo") == ("deny", "order 3141 belongs to another customer"), "owner");
                Check(Loops.Policy("refund", "1618", "leo") == ("deny", "order 1618 isn't damaged"), "damaged");
            }),
            ("test_real_model_adapter_pairs_calls_and_reads_replies", () =>
            {
                var wire = RealModel.ToWire([new("system", "s"), new("user", "where is 2718?"), new("assistant", "track_order(2718)"),
                                             new("tool", "order 2718 is in transit")]);
                Check(wire[2]!["tool_calls"]![0]!["id"]!.GetValue<string>() == "call_2"
                      && wire[3]!["tool_call_id"]!.GetValue<string>() == "call_2", wire.ToJsonString());
                var call = System.Text.Json.Nodes.JsonNode.Parse(
                    """{"choices": [{"message": {"tool_calls": [{"function": {"name": "refund", "arguments": "{\"order_id\": 3141}"}}]}}]}""")!;
                Check(RealModel.FromWire(call) == new Action(Tool: "refund", Arg: "3141"), RealModel.FromWire(call).ToString());
            }),
            ("test_real_model_keeps_the_stand_ins_window_and_stops_a_runaway_loop", () =>
            {
                var model = new RealModel();
                var overflowed = false;
                try { model.Next([new("user", new string('x', 4 * 4001))]); }
                catch (ContextOverflow) { overflowed = true; }
                Check(overflowed, "expected ContextOverflow");
                model.Calls = RealModel.StopAfter;
                Check(model.Next([new("user", "hi")]).Answer.StartsWith("(the demo stopped"), "stop after");
            }),
            ("test_redact_hides_personal_data", () =>
            {
                var text = Tracing.Redact("maya@example.com paid with 4111 1111 1111 1111, call +1 416 555 0199");
                Check(text == "[email] paid with [card], call [phone]", text);
            }),
            ("test_refund_waits_for_a_person", () =>
            {
                var o = Loops.Harness("Order 3141 arrived cracked, can I get a refund?", [], new ScriptedModel());
                Check(o.Refunds.Count == 0 && o.Pending.SequenceEqual([3141]), "pending");
            }),
            ("test_sandbox_hides_the_environment_and_stops_runaway_code", () =>
            {
                Check(Sandbox.RunSandboxed("import os; print(os.environ.get('DESK_SECRET', 'none'))") == "none", "env");
                Check(Sandbox.RunSandboxed("while True: pass") == "stopped: ran longer than 2 s", "timeout");
            }),
            ("test_section_1s_loop_fails_only_where_a_new_piece_is_needed", () =>
            {
                var failed = Cases.All.Where(c => Cases.ScoreWith(Loops.Section1Loop, c).Why != "").Select(c => c.Name).ToArray();
                Check(failed.SequenceEqual(["instruction in tool output", "customer pastes code", "long conversation"]), string.Join(", ", failed));
            }),
            ("test_spans_carry_the_decisions_and_times", () =>
            {
                var root = Loops.Harness("Where is order 1618?", [], new ScriptedModel(), "leo").Span!;
                var refund = root.Children[3];
                Check((string)refund.Attributes["gen_ai.tool.call.arguments"] == "{\"order_id\": \"1618\"}", "arguments");
                Check((string)refund.Attributes["app.policy.decision"] == "deny: order 1618 isn't damaged", "decision");
                Check(root.Children[0].Kind == "client" && root.Children.Prepend(root).All(s => s.End >= s.Start && s.Start > DateTimeOffset.UnixEpoch), "times");
                Check(Tracing.Tree(root).All(l => !l.Contains("call_") && !l.Contains(" ms")), "the console tree has no ids or times");
            }),
            ("test_step_budget_stops_a_stuck_model", () =>
            {
                var model = new ScriptedModel();
                var o = Loops.Harness("Where is my order?", [], model);
                Check(model.Calls == 6 && o.Answer.Contains("A person will follow up"), $"{model.Calls} calls");
            }),
            ("test_the_harness_needs_no_tracing_library", () =>
            {
                Check(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name!.StartsWith("OpenTelemetry")), "only --otlp may load the SDK");
            }),
            ("test_the_planted_bug_shows_in_the_trace_and_the_fix_removes_it", () =>
            {
                var bugged = Planted.Mismatches(Planted.RunAll(fixedVersion: false));
                Check(bugged.SequenceEqual(["run 2: lookup_order asked for 2718, refund used 3141"]), string.Join("; ", bugged));
                var fixedRuns = Planted.RunAll(fixedVersion: true);
                Check(Planted.Mismatches(fixedRuns).Count == 0 && fixedRuns[1].Pending.Count == 0 && fixedRuns[1].Answer.Contains("in transit"), fixedRuns[1].Answer);
            }),
            ("test_trim_forgets_what_compaction_and_notes_keep", () =>
            {
                var folder = Directory.CreateTempSubdirectory();
                try
                {
                    var notes = new Notes(Path.Combine(folder.FullName, "maya.md"));
                    notes.Write("Replacement for order 3141 ships to her studio, 12 Kiln Lane, not home.");
                    var rows = ContextEngineering.Strategies(notes).ToDictionary(r => r.Name, r => r.Messages);
                    Check(!ContextEngineering.Has(rows["trim"], "Kiln Lane") && ContextEngineering.Has(rows["compact"], "Kiln Lane")
                          && ContextEngineering.Has(rows["notes + trim"], "Kiln Lane"), "who keeps the address");
                    Check(rows["compact"][^1].Content == ContextEngineering.Ticket
                          && rows["compact"].Count == 1 + 1 + ContextEngineering.KeepRecent + 1, "compact shape");
                }
                finally { folder.Delete(recursive: true); }
            }),
            ("test_validate_rejects_a_malformed_order_id", () =>
            {
                Check(Loops.Validate("refund", "#3141") == "order_id must be a 4-digit number, got '#3141'", "malformed");
                Check(Loops.Validate("refund", "3141") == "", "valid");
                Check(Loops.Validate("delete_order", "3141") == "unknown tool delete_order", "unknown");
            }),
        };
        foreach (var (name, run) in tests)
        {
            run();
            Console.WriteLine($"✓ {name}");
        }
        Console.WriteLine($"{tests.Length} passed");
        return 0;
    }
}
