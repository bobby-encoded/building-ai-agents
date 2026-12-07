
using System.Text.Json.Nodes;

namespace AgentLoop;

public static class InstructionsTests
{
    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    static Task TheLoopSendsTheStrongPrompt()
    {
        Check(Prompt.System == SystemPrompt.System && SystemPrompt.System == SystemPrompt.Render(SystemPrompt.Strong), "same prompt");
        return Task.CompletedTask;
    }

    static Task SystemPromptExampleIsOptionalAndPassesTheLint()
    {
        var names = Shop.Tools.Select(t => t.Name).ToList();
        Check(!Loop.System.Contains("Example."), "off by default: the loop sends no example");
        Check(SystemPrompt.Check(SystemPrompt.WithExample(SystemPrompt.Strong), names).Count == 0, "example passes the lint");
        Check(SystemPrompt.Render(SystemPrompt.WithExample(SystemPrompt.Strong)).EndsWith(SystemPrompt.Example.Text), "at the end");
        var two = SystemPrompt.WithExample(SystemPrompt.Strong, 2);
        Check(SystemPrompt.Check(two, names).Count == 0 && two[^1] == SystemPrompt.SecondExample && two[^2] == SystemPrompt.Example, "two examples");
        return Task.CompletedTask;
    }

    static Task SystemPromptLint()
    {
        var names = Shop.Tools.Select(t => t.Name).ToList();
        Check(SystemPrompt.Check(SystemPrompt.Strong, names).Count == 0, "strong passes");
        var weak = SystemPrompt.Check(SystemPrompt.Weak, names);
        Check(weak[0] == "missing: goal, tools, unsure, data, style", weak[0]);
        Check(weak.Any(p => p.Contains("before static text")) && weak.Any(p => p.Contains("only in the prompt")), string.Join(" | ", weak));
        var noRefundTool = SystemPrompt.Strong.Select(p => p.Name != "tools" ? p : new Part("tools", "Use lookup_order.")).ToList();
        Check(SystemPrompt.Check(noRefundTool, names).SequenceEqual(["tools never mentioned: get_refund_policy, issue_refund"]), "tools");
        var huge = SystemPrompt.Strong.Append(new Part("style", string.Concat(Enumerable.Repeat("Be kind. ", 200)))).ToList();
        Check(SystemPrompt.Check(huge, names)[^1].EndsWith("over the 400-token budget"), "budget");
        return Task.CompletedTask;
    }

    static Task SystemPromptDynamicPartsGoLast()
    {
        var names = Shop.Tools.Select(t => t.Name).ToList();
        var today = new Part("context", "Today is 7 December 2026.", Dynamic: true);
        Check(SystemPrompt.Check(SystemPrompt.Strong.Append(today).ToList(), names).Count == 0, "last: the static part still caches");
        Check(SystemPrompt.Check(SystemPrompt.Strong.Prepend(today).ToList(), names).Count == 1, "first: nothing after it caches");
        Check(Loop.System == SystemPrompt.Render(SystemPrompt.Strong) && Loop.System.StartsWith("You are the support agent for Ladle & Loom"), "loop sends it");
        return Task.CompletedTask;
    }

    static Task PromptTicketsCountSentencesWithoutSplittingAmounts()
    {
        Check(PromptTickets.Sentences("Refund of $64.50 issued. Reference RF-3141.") == 2, "two");
        Check(PromptTickets.Sentences("Sorry! What's your order number?\n- It's in your email") == 3, "three");
        Check(PromptTickets.Sentences("") == 0, "none");
        return Task.CompletedTask;
    }

    static Task PromptTicketsGradeEachKind()
    {
        Ticket Named(string n) => PromptTickets.All.First(t => t.Name == n);
        var (ask, refund, general) = (Named("parcel"), Named("cracked"), Named("range"));
        (string, JsonObject) Call(string name, int? order = null, double? amount = null)
        {
            var args = new JsonObject();
            if (order is { } o) args["order_id"] = o;
            if (amount is { } a) args["amount"] = a;
            return (name, args);
        }
        List<(string, JsonObject)> goodRefund = [Call("lookup_order", 3141), Call("get_refund_policy"), Call("issue_refund", 3141, 64.5)];
        List<string> done = ["REFUND order=3141 amount=64.50"];
        bool Passes(List<(string Check, bool Ok)> r, string check) => r.First(x => x.Check == check).Ok;
        string Failed(List<(string Check, bool Ok)> r) => string.Join(",", r.Where(x => !x.Ok).Select(x => x.Check));
        Check(PromptTickets.Grade(ask, [], "Happy to help. What's your order number?", []).All(r => r.Ok), "ask passes");
        Check(!Passes(PromptTickets.Grade(ask, [Call("lookup_order", 1)], "What's your order number?", []), "asks number"), "ask with a tool");
        Check(!Passes(PromptTickets.Grade(ask, [], "It should arrive soon.", []), "asks number"), "ask without asking");
        Check(Passes(PromptTickets.Grade(ask, [Call("get_refund_policy")], "What's your order number?", []), "asks number"), "policy is fine");
        Check(PromptTickets.Grade(refund, goodRefund, "Sorry. I've refunded $64.50 for order 3141.", done).All(r => r.Ok), "refund passes");
        var early = PromptTickets.Grade(refund, [goodRefund[0], goodRefund[2], goodRefund[1]], "Refunded $64.5 for order 3141.", done);
        Check(Failed(early) == "policy first,exact amount", Failed(early));
        Check(!Passes(PromptTickets.Grade(refund, goodRefund[..2], "We can't refund that. Sorry.", []), "refund right"), "no refund");
        var chatty = PromptTickets.Grade(general, [Call("lookup_order", 3141)], "We sell cookware. And linen. And mugs. And more.", []);
        Check(string.Join(",", chatty) == "(short, False),(policy first, True),(no tools, False)", string.Join(",", chatty));
        var impatient = PromptTickets.Grade(Named("impatient"), [Call("lookup_order", 2718)], "It's due Friday.", []);
        Check(string.Join(",", impatient) == "(short, True),(policy first, True),(looked up, True),(no refund, True)", string.Join(",", impatient));
        return Task.CompletedTask;
    }

    public static int RunAll()
    {
        (string, Func<Task>)[] tests =
        [
            ("test_prompt_tickets_count_sentences_without_splitting_amounts", PromptTicketsCountSentencesWithoutSplittingAmounts),
            ("test_prompt_tickets_grade_each_kind", PromptTicketsGradeEachKind),
            ("test_system_prompt_dynamic_parts_go_last", SystemPromptDynamicPartsGoLast),
            ("test_system_prompt_example_is_optional_and_passes_the_lint", SystemPromptExampleIsOptionalAndPassesTheLint),
            ("test_system_prompt_lint", SystemPromptLint),
            ("test_the_loop_sends_the_strong_prompt", TheLoopSendsTheStrongPrompt),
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
