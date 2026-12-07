# Lab 5.9 answers

Try for twenty minutes before you read this. Each bug shows up in one test and in one place in the trace.
Every fix is a few lines in `python/broken_agent.py` or `csharp/BrokenAgent.cs`; nothing else needs to change.
After all four, `uv run lab.py test` (or `dotnet run -- test`) prints 4/4.

## 1 · lab-1: every result goes back with the first call's id (lesson 1.2, the loop)

**The test:** tool_order fails: lookup_order and get_refund_policy ran, issue_refund never did.

**The trace:** the model asked for two tools in one turn, `[toolu_01]` and `[toolu_02]`. Both tool rows say
`tool_result for toolu_01`, and the next line is the API's 400: `tool_use toolu_02 has no tool_result right after it`.

**The bug:** the loop saves `calls[0]`'s id before the `for` loop and uses it for every result. With one call per turn
it works, which is why the other three tickets never hit it.

**The fix:** use each call's own id.

```python
for call in calls:
    output = run_tool(call["name"], call["input"])
    tool_use_id = call["id"]
```

```csharp
foreach (var call in calls)
{
    var toolUseId = call.Id;
    var output = RunTool(call.Name, call.Input!);
```

## 2 · lab-2: a reply cut off at max_tokens is sent as the answer (lessons 1.2 and 1.8, stop reasons)

**The test:** the stop-reason check fails: `sent a reply that stopped on max_tokens as the answer`.

**The trace:** the last model turn says `max_tokens`, and the next row sends its half sentence to the customer.

**The bug:** the loop decides it's finished when there are no tool calls. A reply cut off at max_tokens has no tool
calls either. Raising `MAX_TOKENS` hides it for this ticket and leaves the bug for the next long one.

**The fix:** decide on the stop reason, the way section 1's loop does: `end_turn` is an answer, `tool_use` runs the
tools, anything else ends the run without sending the text.

```python
if reply["stop_reason"] == "end_turn":
    trace({"event": "answer", "stop_reason": reply["stop_reason"], "text": text})
    return {"answer": text, "answered": True, "stop_reason": reply["stop_reason"]}
if reply["stop_reason"] != "tool_use":
    return {"answer": CUT_OFF, "answered": False, "stop_reason": reply["stop_reason"]}
```

```csharp
if (reply.StopReason == "end_turn")
{
    trace(new() { ["event"] = "answer", ["stop_reason"] = reply.StopReason, ["text"] = text });
    return new RunResult(text, true, reply.StopReason);
}
if (reply.StopReason != "tool_use") return new RunResult(CutOff, false, reply.StopReason);
```

## 3 · lab-3: the amount rule lives only in the prompt (lesson 1.4, tool contracts)

**The test:** the arguments grader fails: `refund $80.00 for order 3141, lookup said $64.50`.

**The trace:** `issue_refund(order_id=3141, amount=80.00)` went through. The customer asked for $80; the order total
is $64.50.

**The bug:** the system prompt says a refund is always for the full total, and the tool's description says so too.
Nothing checks it. A model that trusts the customer's figure moves the wrong amount of money.

**The fix:** check it in the tool, so the rule holds whatever the model reads. The stand-in then retries with the
right amount, and the grader only grades refunds that went through.

```python
if abs(amount - ORDERS[order_id]["total"]) > 0.005:
    return f"error: a refund must be the order's full total, ${ORDERS[order_id]['total']:.2f}. Nothing was refunded."
```

```csharp
if (Math.Abs(amount - Orders[id].Total) > 0.005)
    return $"error: a refund must be the order's full total, ${Money(Orders[id].Total)}. Nothing was refunded.";
```

## 4 · lab-4: a tool returns all 230 orders, and the rules fall out of the window (lesson 1.5, short tool results)

**The test:** refund_outcome fails: `refunded=True, want False`. Order 2718 is still in transit.

**The trace:** `find_orders(customer="leo")` returned 11,324 characters. The next model turn is at about 2,900
tokens, over the stand-in's 2,000-token window, so the start of the prompt (the system prompt with its rules) was
dropped. With no rules left, it refunded straight away and never checked the policy.

**The bug:** `find_orders` ignores `customer` and returns every order in the shop.

**The fix:** return only that customer's orders, and only a few.

```python
mine = [order_line(i) for i, o in ORDERS.items() if o["customer"] == str(args["customer"]).lower()]
return "\n".join(mine[:5]) or f"No orders for {args['customer']}."
```

```csharp
var customer = Convert.ToString(args["customer"], CultureInfo.InvariantCulture)!.ToLowerInvariant();
var mine = Orders.Where(o => o.Value.Customer == customer).Select(o => OrderLine(o.Key)).Take(5).ToList();
return mine.Count > 0 ? string.Join("\n", mine) : $"No orders for {args["customer"]}.";
```

(In C#, wrap the two `find_orders` lines in braces.)

## What the stand-in is, and isn't

The stand-in is scripted so that each bug fires every time. Two of its behaviours copy real systems: the Messages API
rejects a tool_use without a matching tool_result, and a server whose context window is too small for the prompt has
to cut it or refuse it (this one cuts the start, so the system prompt goes first). A real model won't fail the same way on every run. Try `--local` to see what Gemma
does with the same four tickets, before and after your fixes.
