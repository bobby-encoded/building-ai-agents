# 6 · Watching the agent after release

Read with: [Monitoring](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-06-monitoring)

## Nothing crashes when an agent is wrong

Ordinary software tells you when it breaks. Agents mostly don't: a tool call succeeds with the wrong order, a fluent
reply quotes the wrong policy, and nothing crashes. So after release you watch: a trace of every ticket, a short daily
report, a safe way to release changes, and an off switch.

## Version 3 passes every test

Version 3 of Ladle & Loom's agent passes every golden case. It goes to 9 of 40 customers first, and nobody in that
group is handed to a person. But this version looks every order up twice: calls per ticket go from 2.3 to 2.8, which
is 23% more against a budget of 10%, so it is rolled back to version 2. No eval measured that and no customer would have
complained. Only real traffic showed it.

This section watches section 1's agent, so there's nothing new to learn about the agent itself.

## Run it

```bash
cd section-06-monitoring/python
uv run main.py trace             # two tickets, each printed as its tree of spans
uv run main.py trace --bug       # the same, with a planted caching bug only the trace shows
uv run main.py trace --otlp      # also send the spans to a trace viewer (see below)
uv run main.py trace --local     # a real model on your machine (Ollama, free); --live for Claude
uv run main.py report            # the daily report over 40 tickets
uv run main.py release           # gate, shadow and canary: v2 replaces v1, then v3 tries to replace v2
uv run main.py ab                # an A/B test of v1 against v2
DESK_KILL_SWITCH=1 uv run main.py report    # the off switch
uv run tests.py

cd section-06-monitoring/csharp
dotnet run -- trace              # every command is the same; dotnet run -- --test for the tests
```

Python and C# print the same output for every command.

## The code

| File | What it does |
|---|---|
| `desk.py` · `Desk.cs` | Section 1's loop with a span around each model call and tool call; the kill switch; three versions of the agent; the planted bug and the dry-run tools |
| `traces.py` · `Traces.cs` | Collects a ticket's spans and prints them as a tree |
| `report.py` · `Report.cs` | The daily report: six lines, each with a budget or an alert |
| `release.py` · `Release.cs` | Gate, shadow, canary and A/B, with customers split by a stable hash |
| `tests.py` · `Tests.cs` | 12 tests, offline |

The three versions are section 1's scripted stand-in with one behaviour changed each: v1 hands a ticket with no order
number to a person, v2 asks for the number, v3 looks every order up twice.

## 1. One trace per ticket

A trace is the record of one ticket: every model call, every tool call with its arguments and result. Each step is a
span, named by the OpenTelemetry GenAI conventions (`invoke_agent`, `chat`, `execute_tool`), so any trace viewer can
show it. `uv run main.py trace` (results cut short):

```
  invoke_agent desk                 app.customer=maya
                                    gen_ai.agent.version=v2
    chat scripted-stand-in-v2       gen_ai.usage.input_tokens=403
                                    gen_ai.usage.output_tokens=7
    execute_tool lookup_order       gen_ai.tool.call.arguments={"order_id":3141}
                                    gen_ai.tool.call.result=Order 3141: Ceramic pour-over set, total $6...
    ...
    execute_tool issue_refund       gen_ai.tool.call.arguments={"order_id":3141,"amount":64.5}
                                    gen_ai.tool.call.result=Refund of $64.50 issued for order 3141. Ref...
```

With `--bug`, someone has cached the last lookup without keying it by order number. Leo asks about order 2718 and
gets Maya's pour-over set. The trace shows the model asked for the right order and the tool returned the wrong one:

```
    execute_tool lookup_order       gen_ai.tool.call.arguments={"order_id":2718}
                                    gen_ai.tool.call.result=Order 3141: Ceramic pour-over set, total $6...
```

The span around each tool call, in Python:

```python
with tracer.start_as_current_span(f"execute_tool {call.name}", kind=SpanKind.INTERNAL, attributes={
        "gen_ai.operation.name": "execute_tool", "gen_ai.tool.name": call.name,
        "gen_ai.tool.call.id": call.id,
        "gen_ai.tool.call.arguments": json.dumps(call.args, separators=(",", ":"))}) as span:
    result = execute(by_name, call.name, call.id, call.args, approve_all)
    span.set_attribute("gen_ai.tool.call.result", result.output[:RESULT_CHARS])
```

In C# a span is an `Activity` from `System.Diagnostics`; with nothing listening, `StartActivity` returns null and costs
almost nothing. Tool arguments and results are recorded on purpose (order numbers and shop records). The ticket's own
text is not, because customers type personal details into it, and a test checks that.

**See it in a trace viewer.** The Aspire dashboard runs locally for free:

```bash
docker run --rm -it -p 127.0.0.1:18888:18888 -p 127.0.0.1:4318:18890 -e ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true \
  mcr.microsoft.com/aspire/dashboard:17.0
uv run main.py trace --otlp      # then open http://localhost:18888 → Traces (service desk-py; desk-cs from C#)
```

## 2. The daily report

`uv run main.py report`:

```
  tickets               40
  cost per ticket       $0.002215               budget $0.01          ok
  p95 reply time        5.7 s                   budget 8.0 s          ok
  handed to a person    0 of 40, 0%             alert over 30%        ok
  refunds issued        8, $516.00              read each one
  spot-checked replies  4 of 5 ok, 80%          alert under 90%       too few to judge
```

Cost and time are estimates on the stand-in; on real traffic they come from the model's usage numbers and measured
times. The last line is a person reading a few random replies. Five is too few to judge, and the report says so
instead of alerting on noise.

## 3. Feedback becomes a test

A reply a person marks wrong becomes a golden case that fails until the bug is fixed. Section 5 shows the step
(`uv run evals.py promote`). Here, the gate's third case came from that: v1 told a customer with no order number "a
person will follow up" instead of asking for it.

## 4. Release a change a step at a time

`uv run main.py release`:

```
v2 replaces v1?
  gate     3 of 3 golden cases pass
  shadow   1 of 5 answers differ; 1 refund dropped (a dry run)
  canary   9 of 40 customers on v2: handed to a person 6/31 → 0/9; calls per ticket 2.3 → 2.0
  → promote v2

v3 replaces v2?
  gate     3 of 3 golden cases pass
  shadow   0 of 5 answers differ; 1 refund dropped (a dry run)
  canary   9 of 40 customers on v3: handed to a person 0/31 → 0/9; calls per ticket 2.3 → 2.8
  → roll back to v2: calls per ticket up 23% (budget +10%)
```

- Gate: the golden cases must pass.
- Shadow: the new version answers the same tickets, but nothing it says is sent and its refunds are dropped.
- Canary: a fixed 20% of customers get it, chosen by hashing the customer id (FNV-1a, the same in both languages),
  so a customer always sees the same version. Roll back automatically if hand-offs or calls per ticket get worse.

v3 passed every eval and was rolled back for cost. Only real traffic showed it.

**An A/B test** asks "is it better?" rather than "is it safe?". `uv run main.py ab`:

```
  v1: 80 of 100 handled without a person, 80%
  v2: 100 of 100 handled without a person, 100%
  difference +20 points, give or take 8
  → v2 is better
```

It calls a winner only when the gap is bigger than the 95% margin, and refuses below 50 tickets per version. The
stand-in ends every ticket of a kind the same way; a real model wobbles, which is what the margin is for.

## 5. A new model is a release too

A model upgrade changes behaviour the same way a prompt change does, so it goes through the same steps:

1. Pin the exact model id in settings, never "latest". The course reads `CLAUDE_MODEL` (default
   `claude-sonnet-5-5`) and `LOCAL_MODEL` (default `gemma4:e4b-it-q4_K_M`), so the code never changes when the model
   does.
2. Run the evals on the new model against the saved baseline, from section 5:
   ```bash
   cd section-05-evals/python
   CLAUDE_MODEL=<new model id> uv run evals.py gate --live     # or LOCAL_MODEL=<name> ... --local
   ```
3. Then shadow and canary it like any other version, watching hand-offs, calls per ticket and cost. A newer model
   can be better on every eval and still cost more per ticket.
4. Keep the old id in settings until the canary is promoted, so rolling back is one setting.

Providers retire old models on a published schedule (see Anthropic's
[model deprecations](https://platform.claude.com/docs/en/about-claude/model-deprecations)), so plan upgrades before
you're forced into one.

## 6. Watch for drift, and keep an off switch

- Run the golden set against the live model on a schedule and compare with the baseline. Customers' words change,
  suppliers' APIs change, models change. None of it raises an error.
- `DESK_KILL_SWITCH=1` hands every ticket to a person without calling the model: the report then shows 40 of 40
  handed over. Test it before you need it.

## Choices about what to watch

| Decision | Why |
|---|---|
| One trace per ticket, with spans named by the OpenTelemetry GenAI conventions | Any trace viewer can show it, and a wrong tool result is visible beside the right request |
| Tool arguments and results are recorded. The ticket's own text is not | Customers type personal details into tickets |
| A short daily report, with a person reading a few random replies | A fluent wrong reply raises no error, and a few numbers get read where fifty don't |
| A change goes out in steps: gate, shadow, then a canary on a fixed 20% of customers | A version can pass every eval and still be rolled back for cost. Only real traffic shows it |
| Canary customers are chosen by hashing the customer id | A customer always sees the same version |
| A new model is a release: a pinned model id, the evals against the baseline, then shadow and canary | A model upgrade changes behaviour the same way a prompt change does |
| The golden set runs against the live model on a schedule | Customers' words, suppliers' APIs and models all change without raising an error |
| An off switch that hands every ticket to a person, tested before it is needed | The day you need it is a bad day to find out it doesn't work |

## What you can leave out

- A canary needs traffic. With a handful of tickets a day, have a person read every reply for the first week instead.
- Don't build a fifty-chart dashboard. Six numbers someone reads beat fifty nobody does.
- Don't record ticket text or card numbers in traces just because it's easy.

## Try it

- Change `CANARY_PERCENT` to 50 and rerun `release`. Does v3 still roll back?
- Lower `CALLS_BUDGET_PERCENT` to 5 and see whether v2 still gets promoted.
- Run `ab` with `customers=40` (in `release.py`'s `ab`), and read why it won't call a winner.
- Send `trace --otlp` to the Aspire dashboard and find the `execute_tool lookup_order` span with the wrong result.

## On Azure and AWS

The course runs locally. In a cloud account these do the same jobs (checked 2026-12-06; names change, so follow the
link):

| Here | Azure | AWS |
|---|---|---|
| Traces over OTLP, viewed in Aspire | [Azure Monitor Application Insights](https://learn.microsoft.com/en-us/azure/azure-monitor/app/opentelemetry-enable) (OpenTelemetry distro) | [CloudWatch Application Signals / X-Ray](https://docs.aws.amazon.com/AmazonCloudWatch/latest/monitoring/CloudWatch-Application-Signals.html) with the ADOT collector |
| Canary by hashed customer id | [Azure App Configuration feature flags](https://learn.microsoft.com/en-us/azure/azure-app-configuration/concept-feature-management) (percentage targeting) | [AppConfig feature flags](https://docs.aws.amazon.com/appconfig/latest/userguide/appconfig-creating-configuration-and-profile-feature-flags.html) |

Watch the cost of hosted logging and tracing: keep sampling and retention limits on, and check what ingestion costs
before you send every span.

Next: [section 7, MCP](../section-07-mcp/README.md): one set of tools shared by every agent and app.
