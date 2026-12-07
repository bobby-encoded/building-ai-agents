
using System.Text.Json.Nodes;

namespace AgentLoop;

public static class Tests
{
    static readonly Dictionary<string, AgentTool> ByName = Shop.Tools.ToDictionary(t => t.Name);
    const string Refund = "Order 3141 arrived cracked, refund please";
    static void Quiet(string _) { }
    static bool Yes(string _, JsonObject __) => true;

    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    static JsonObject RefundArgs() => new() { ["order_id"] = 3141, ["amount"] = 64.5 };

    static async Task ApprovalFailsClosedWithoutATerminal()
    {
        Shop.AuditLog.Clear();
        bool Nobody(string name, JsonObject args) => Approval.Approve(name, args, env: _ => null, interactive: false, say: Quiet);
        Check(!Nobody("issue_refund", RefundArgs()), "no terminal must refuse");
        var answer = await Loop.Run(new ScriptedModel(), Refund, Shop.Tools, Nobody, log: Quiet);
        Check(Shop.AuditLog.Count == 0 && answer.Contains("person"), answer);
    }

    static Task CachingNeedsTheMinimumThenPays()
    {
        List<Usage> small = [new(200, 10), new(300, 10)];
        Check(Cost.WithCache(small).Sum(u => Cost.Usd(u)) == small.Sum(u => Cost.Usd(u)), "small prompts don't cache");
        var big = Cost.PlusHandbook(small);
        var cached = Cost.WithCache(big);
        Check(cached[0].CacheWrite == 3200 && cached[1].CacheRead == 3200 && cached[1].CacheWrite == 100, "read and write");
        Check(cached.Sum(u => Cost.Usd(u)) < 0.7 * big.Sum(u => Cost.Usd(u)), "cheaper");
        return Task.CompletedTask;
    }

    sealed class Replays(params Reply[] replies) : IChatModel
    {
        readonly Queue<Reply> queue = new(replies);
        public int Calls { get; private set; }

        public Task<Reply> Create(string system, List<Turn> history, IReadOnlyList<AgentTool> tools)
        {
            Calls++;
            return Task.FromResult(queue.Dequeue());
        }
    }

    static async Task EveryStopReasonIsHandled()
    {
        Shop.AuditLog.Clear();
        List<ToolCall> refund = [new("t1", "issue_refund", RefundArgs())];
        var cut = await Loop.Run(new Replays(new Reply("Refunding", refund, StopReason: "max_tokens")), Refund, Shop.Tools, Yes, log: Quiet);
        Check(cut == Loop.CutOff && Shop.AuditLog.Count == 0, cut);
        Check(await Loop.Run(new Replays(new Reply("", [], StopReason: "refusal")), Refund, Shop.Tools, Yes, log: Quiet) == Loop.Refused, "refusal");
        var paused = new Replays(new Reply("", [], StopReason: "pause_turn"), new Reply("Done.", [], StopReason: "end_turn"));
        Check(await Loop.Run(paused, Refund, Shop.Tools, Yes, log: Quiet) == "Done." && paused.Calls == 2, "pause_turn");
        var odd = await Loop.Run(new Replays(new Reply("", [], StopReason: "something_new")), Refund, Shop.Tools, Yes, log: Quiet);
        Check(odd.StartsWith("Stopped: unexpected stop reason 'something_new'"), odd);
    }

    static async Task PauseTurnDoesNotUseUpATurnButCannotLoopForever()
    {
        var pause = new Reply("", [], StopReason: "pause_turn");
        var once = new Replays(pause, new Reply("Done.", [], StopReason: "end_turn"));
        Check(await Loop.Run(once, Refund, Shop.Tools, Yes, maxTurns: 1, log: Quiet) == "Done.", "a pause is not a turn");
        var forever = new Replays(Enumerable.Repeat(pause, 10).ToArray());
        Check(await Loop.Run(forever, Refund, Shop.Tools, Yes, log: Quiet) == Loop.Paused && forever.Calls == 4, "pause cap");
    }

    static async Task AToolThatThrowsBecomesAnErrorResult()
    {
        static string CarrierDown(JsonObject _) => throw new TimeoutException("carrier API timed out at 10.0.0.7 with key sk-secret");
        var slow = ByName["lookup_order"] with { Run = CarrierDown };
        var result = Loop.Execute(new() { ["lookup_order"] = slow }, "lookup_order", "t1", new() { ["order_id"] = 2718 }, Yes);
        Check(result.IsError && result.Output.Contains("unavailable"), result.Output);
        Check(!result.Output.Contains("10.0.0.7") && !result.Output.Contains("sk-secret") && !result.Output.Contains("Timeout"), result.Output);
        var calls = new Replays(new Reply("", [new("t1", "lookup_order", new() { ["order_id"] = 2718 })]),
                                new Reply("Sorry, a person will follow up.", [], StopReason: "end_turn"));
        Check(await Loop.Run(calls, "Where is order 2718?", [slow], Yes, log: Quiet) == "Sorry, a person will follow up.", "loop goes on");
    }

    static Task ValidationAcceptsABooleanOnlyWhereOneIsWanted()
    {
        var wrap = new AgentTool("wrap_order", "Gift-wrap an order.",
            [new("order_id", "integer", "The order."), new("gift", "boolean", "Wrap it as a gift.")], ["order_id"], _ => "ok");
        Check(Shop.Validate(wrap, new() { ["order_id"] = 3141, ["gift"] = true }) is null, "bool where wanted");
        Check(Shop.Validate(wrap, new() { ["order_id"] = true }) == "field 'order_id' must be integer", "bool is not an integer");
        Check(Shop.Validate(wrap, new() { ["order_id"] = 3141, ["gift"] = "yes" }) == "field 'gift' must be boolean", "string is not a bool");
        return Task.CompletedTask;
    }

    static async Task HumanRejectsRefund()
    {
        Shop.AuditLog.Clear();
        var answer = await Loop.Run(new ScriptedModel(), Refund, Shop.Tools, (_, _) => false, log: Quiet);
        Check(Shop.AuditLog.Count == 0, string.Join(",", Shop.AuditLog));
        Check(answer.Contains("person"), answer);
    }

    static Task LocalModelWireFormat()
    {
        var saidStop = LocalModel.FromWire(JsonNode.Parse("""
            {"choices": [{"finish_reason": "stop", "message": {"content": "", "tool_calls": [
              {"id": "c1", "type": "function", "function": {"name": "lookup_order", "arguments": "{\"order_id\": 3141}"}}]}}],
             "usage": {"prompt_tokens": 300, "completion_tokens": 20}}
            """)!);
        Check(saidStop.StopReason == "tool_use" && (int)saidStop.ToolCalls[0].Args["order_id"]! == 3141, "tool call");
        Check(saidStop.Usage.InputTokens == 300, "usage");
        var cut = LocalModel.FromWire(JsonNode.Parse("""{"choices": [{"finish_reason": "length", "message": {"content": "Let me"}}]}""")!);
        Check(cut.StopReason == "max_tokens", "length");
        List<Turn> history = [new("user", Text: "hi"), new("assistant", Reply: saidStop),
            new("user", Results: [new ToolResult("c1", "not found", IsError: true)])];
        var wire = LocalModel.ToWire("system", history);
        Check(string.Join(",", wire.Select(m => m!["role"]!.GetValue<string>())) == "system,user,assistant,tool", "roles");
        Check(wire[2]!["tool_calls"]![0]!["id"]!.GetValue<string>() == "c1"
              && wire[3]!.ToJsonString() == """{"role":"tool","tool_call_id":"c1","content":"[error] not found"}""", "tool result");
        return Task.CompletedTask;
    }

    static Task OnlyAutoApprove1OrAYesApproves()
    {
        Check(Approval.Approve("issue_refund", RefundArgs(), env: k => k == "AUTO_APPROVE" ? "1" : null, interactive: false, say: Quiet), "AUTO_APPROVE=1");
        Check(!Approval.Approve("issue_refund", RefundArgs(), env: k => k == "AUTO_APPROVE" ? "yes" : null, interactive: false, say: Quiet), "AUTO_APPROVE=yes");
        Check(Approval.Approve("issue_refund", RefundArgs(), env: _ => null, interactive: true, ask: _ => "y"), "y");
        Check(!Approval.Approve("issue_refund", RefundArgs(), env: _ => null, interactive: true, ask: _ => ""), "empty");
        return Task.CompletedTask;
    }

    static async Task RefundHappyPath()
    {
        Shop.AuditLog.Clear();
        var answer = await Loop.Run(new ScriptedModel(), Refund, Shop.Tools, Yes, log: Quiet);
        Check(Shop.AuditLog.SequenceEqual(["REFUND order=3141 amount=64.50"]), string.Join(",", Shop.AuditLog));
        Check(answer.Contains("RF-3141"), answer);
    }

    static async Task StandInCountsTokensAndCost()
    {
        Shop.AuditLog.Clear();
        var model = new ScriptedModel();
        await Loop.Run(model, Refund, Shop.Tools, Yes, log: Quiet);
        Check(model.Calls == 4 && model.PerCall.Count == 4, "calls");
        Check(model.PerCall[0].Prompt < model.PerCall[^1].Prompt, "the history grows every call");
        Check(Cost.Usd(model.Usage) is > 0 and < 0.01, "cost");
    }

    static async Task StatusQuestionTakesNoAction()
    {
        Shop.AuditLog.Clear();
        var answer = await Loop.Run(new ScriptedModel(), "Where is order 2718?", Shop.Tools, Yes, log: Quiet);
        Check(Shop.AuditLog.Count == 0 && answer.Contains("In transit"), answer);
    }

    static Task TaskShapedToolsUseFewerCallsAndTokensAndRecoverFromATypo()
    {
        var api = ToolDesign.Tasks.Select(t => ToolDesign.Run(t.Api)).ToList();
        var shaped = ToolDesign.Tasks.Select(t => ToolDesign.Run(t.Shaped)).ToList();
        Check(api.Sum(a => a.Calls) > shaped.Sum(t => t.Calls) && api.Sum(a => a.Tokens) > 10 * shaped.Sum(t => t.Tokens), "cheaper");
        Check(!ToolDesign.CanContinue(api[1].Last) && shaped[1].Last.Contains("Recent orders: 3141"), "typo");
        return Task.CompletedTask;
    }

    sealed class AlwaysCallsATool : IChatModel
    {
        public Task<Reply> Create(string system, List<Turn> history, IReadOnlyList<AgentTool> tools) =>
            Task.FromResult(new Reply("", [new ToolCall($"t{history.Count}", "get_refund_policy", [])]));
    }

    static async Task TurnLimitStopsAStuckModel()
    {
        var answer = await Loop.Run(new AlwaysCallsATool(), "hi", Shop.Tools, Yes, maxTurns: 3, log: Quiet);
        Check(answer == "Stopped after 3 turns without a final answer.", answer);
    }

    static Task ValidationBlocksBadInput()
    {
        var refund = ByName["issue_refund"];
        Check(Shop.Validate(refund, new JsonObject { ["order_id"] = 3141 }) == "missing required field 'amount'", "missing");
        Check(Shop.Validate(refund, new JsonObject { ["order_id"] = "3141", ["amount"] = 64.5 }) == "field 'order_id' must be integer", "type");
        Check(Shop.Validate(refund, new JsonObject { ["order_id"] = 3141, ["amount"] = 64.5, ["note"] = "x" }) == "unknown field 'note'", "unknown");
        Check(Shop.Validate(refund, new JsonObject { ["order_id"] = 3141, ["amount"] = 640.0 }) == "amount 640.00 does not equal the order total 64.50", "amount");
        Check(Shop.Validate(refund, RefundArgs()) is null, "valid");
        return Task.CompletedTask;
    }

    public static int RunAll()
    {
        (string Name, Func<Task> Run)[] tests =
        [
            ("test_a_tool_that_throws_becomes_an_error_result", AToolThatThrowsBecomesAnErrorResult),
            ("test_approval_fails_closed_without_a_terminal", ApprovalFailsClosedWithoutATerminal),
            ("test_caching_needs_the_minimum_then_pays", CachingNeedsTheMinimumThenPays),
            ("test_every_stop_reason_is_handled", EveryStopReasonIsHandled),
            ("test_human_rejects_refund", HumanRejectsRefund),
            ("test_local_model_wire_format", LocalModelWireFormat),
            ("test_only_auto_approve_1_or_a_yes_approves", OnlyAutoApprove1OrAYesApproves),
            ("test_pause_turn_does_not_use_up_a_turn_but_cannot_loop_forever", PauseTurnDoesNotUseUpATurnButCannotLoopForever),
            ("test_refund_happy_path", RefundHappyPath),
            ("test_stand_in_counts_tokens_and_cost", StandInCountsTokensAndCost),
            ("test_status_question_takes_no_action", StatusQuestionTakesNoAction),
            ("test_task_shaped_tools_use_fewer_calls_and_tokens_and_recover_from_a_typo", TaskShapedToolsUseFewerCallsAndTokensAndRecoverFromATypo),
            ("test_turn_limit_stops_a_stuck_model", TurnLimitStopsAStuckModel),
            ("test_validation_accepts_a_boolean_only_where_one_is_wanted", ValidationAcceptsABooleanOnlyWhereOneIsWanted),
            ("test_validation_blocks_bad_input", ValidationBlocksBadInput),
        ];
        foreach (var (name, run) in tests)
        {
            run().GetAwaiter().GetResult();
            Console.WriteLine($"✓ {name}");
        }

        Console.WriteLine($"{tests.Length} passed");
        return 0;
    }
}
