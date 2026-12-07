# Day one and every day after: what to watch

Part of [section-16-capstone](../README.md).

The gate says the desk was good on the tickets you thought of. The first day says what customers actually send.
`watch.py` (`dotnet run -- --watch`) plays twelve first-day tickets through the desk (`data/day-one.jsonl`), then
reads only the audit log's events, the approvals waiting, the payments nobody has settled, and five replies a person
spot-checked. Every audit event is
structured data, so the report counts fields; it never parses text:

```
Day one · support-desk/3.0 · 12 tickets read from the audit log (68 events)

  cost per ticket        $0.000118 estimated      budget $0.01               ok
  p95 reply time         6.0 s estimated          budget 8.0 s               ok
  handed to a person     3 of 12, 25%             alert over 30%             ok
  off-topic replies      1 of 12, 8%              alert over 30%             ok
  actions blocked        1 of 12, 8%              read each one              ok
  injections screened    1 of 12, 8%              read each one              ok
  approvals waiting      1                        alert over 5               ok
  payments unsettled     0                        alert over 0               ok
  audit chain            intact                   alert if broken            ok
  spot-checked replies   4 of 5 ok, 80%           alert under 90%, 7 days    too few to judge

Why tickets went to a person:
  1  input screen
  1  tracking unavailable
  1  no help article answers it

Wrong replies a person found (each one becomes a golden case, section 5):
  r-0003  Where is order 1618?  says delivered, but not what to do if it never arrived

0 alerts
```

(The scripted model's numbers; with a real model, cost and time say "measured".)

- Cost per ticket and p95 reply time against the brief's budget. A jump usually means a prompt or model change,
  or a loop taking more steps than it used to.
- Handed to a person, with the reasons: every ticket the desk didn't finish, whatever stopped it (the input
  screen, a held reply, a tool that was down, the step budget, a failed model call, no article), and every refund
  whose payment the provider declined or didn't answer after a person approved it. Rising shares are where the next
  help article, skill or golden case comes from.
- Actions blocked and **injections screened**: someone trying the desk, or a planted instruction in data. Read
  every one, and add new attacks to the red-team suite.
- Approvals waiting: refunds stuck in the queue are a customer waiting on a person.
- Payments unsettled: approvals left `unknown` or `paying`, where money may have left with no record that it did.
  Any one is an alert: a person settles it with the provider (see [Where each part runs](../README.md#where-each-part-runs))
  (`test_the_morning_report_alerts_on_an_unsettled_payment`).
- Audit chain: broken means a row changed without the key. That one wakes you up at night.
- Spot checks: a person reads a few replies every day; each wrong one becomes a golden case. They alert on a
  rolling week, and only once it holds 20 checks: at five a day, one wrong reply moves a day's score by twenty points.
  Each spot check names its run and its ticket, and the report checks they match the log.

### One trace per ticket

The morning report counts. A trace shows one ticket's path. Set `OTEL_EXPORTER_OTLP_ENDPOINT` and the desk sends one
OpenTelemetry trace per ticket over OTLP/HTTP (`telemetry.py`, `Telemetry.cs`); leave it unset and every span is a
no-op, so nothing leaves the process and the offline output doesn't change. The viewer is the Aspire dashboard from
section 6, started the same way:

```bash
docker run --rm -d --name aspire-dashboard -p 127.0.0.1:18888:18888 -p 127.0.0.1:4317:18889 -p 127.0.0.1:4318:18890 \
  -e ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true mcr.microsoft.com/aspire/dashboard:17.0
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4318 uv run demo.py     # dotnet run -- --demo, the same way
# open http://localhost:18888, Traces: support-desk-py and support-desk-cs (OTEL_SERVICE_NAME changes the name)
docker stop aspire-dashboard
```

The refund ticket from the walkthrough, as a tree:

```
invoke_agent support-desk         gen_ai.agent.name, app.status=waiting_approval
  guardrail runtime               app.guardrail.result=pass
  guardrail input                 app.guardrail.result=pass
  chat scripted                   gen_ai.request.model, gen_ai.usage.input_tokens, finish_reasons
  execute_tool lookup_order       gen_ai.tool.call.arguments={"order_id":3141}, app.policy.decision=allow
  chat scripted
  execute_tool request_refund     app.policy.decision=allow: waiting
  chat scripted
  guardrail output                app.guardrail.result=pass
  approve_refund                  app.approver=sam, app.decision=paid
    payment refund                app.payment.idempotency_key=refund:order:3141, app.payment.result=paid
```

The approval happens minutes or hours later, in another request, and still joins the ticket's trace: the run keeps
its trace id in SQLite. A held reply shows up as `guardrail output` with `app.check.problem`, a tool-layer refusal as
`app.policy.decision=deny: ...`, a failed model call as a `chat` span with `error.type`.
`test_one_ticket_is_one_trace_with_the_expected_spans` checks that shape in both languages, and
`test_a_ticket_and_its_approval_over_http_are_one_trace` checks it through the web service. That second test earns its
place in C#: ASP.NET Core opens a request `Activity` of its own, which the desk doesn't record, and the SDK's
default sampler is ["`ParentBased(root=AlwaysOn)`"](https://opentelemetry.io/docs/specs/otel/trace/sdk/#built-in-samplers),
which drops a span whose parent wasn't sampled. A ticket span started under that request would be dropped with every
span beneath it. So the ticket starts its own trace (`Telemetry.Root`), and the web service's traces reach the
dashboard like the command line's. ASP.NET Core's own instrumentation package would add the request spans too, as
traces of their own next to the ticket's.

Span names and attributes follow OpenTelemetry's GenAI semantic conventions, which are still marked Development:
[`invoke_agent` for an agent running in your process](https://github.com/open-telemetry/semantic-conventions-genai/blob/main/docs/gen-ai/gen-ai-agent-spans.md)
(INTERNAL), [`chat {model}` for a model call](https://github.com/open-telemetry/semantic-conventions-genai/blob/main/docs/gen-ai/client-inference.md)
(CLIENT), and [`execute_tool {tool}` for a tool call](https://github.com/open-telemetry/semantic-conventions-genai/blob/main/docs/gen-ai/execute-tool.md)
(INTERNAL). The conventions make tool arguments and results opt-in, because they can hold personal data. Here they
hold order numbers and shop records, never the ticket's own text, and each result is cut to 300 characters. The
`app.*` attributes are the desk's own. A cloud trace store bills by the data it takes in, so before you point
`OTEL_EXPORTER_OTLP_ENDPOINT` at one, set a budget alert and a sampling rate.

### Every day after

The model under the desk can change without you changing anything. So the gate runs again every day, against the
live model, and compares with a baseline you saved on a day you trusted it: it fails only on a regression.

```bash
DESK_MODEL=claude uv run evals.py --save-baseline ../data/live-baseline.json   # once, on a good day
DESK_MODEL=claude uv run evals.py --baseline ../data/live-baseline.json        # every day: exit code 1 on a regression
```

A flag the gate doesn't know, or one with no value, stops it with exit code 2 before anything runs, and so does a
baseline file that isn't there. A typo in the scheduled command can't skip the regression check and pass
(`test_the_gate_refuses_flags_it_does_not_know`).

The offline checks run on every pull request instead: `.github/workflows/ci.yml` runs both languages' tests, the gate
and the broken variant, on the scripted model, with no secrets and no paid calls. Each action in it is pinned to a commit
SHA, with its release in a comment: a tag can be moved to point at other code, a commit can't. This workflow runs once
this folder is its own repository. Inside the course repo it doesn't run, because GitHub only runs workflows from a repository's
root `.github/workflows/` folder.

The live gate on GitHub Actions is a scheduled workflow with the key as a repository secret (one with a low spend
limit):

```yaml
on:
  schedule:
    - cron: "0 6 * * *"          # every morning, 06:00 UTC
jobs:
  live-gate:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1   # v7.0.1
      - uses: astral-sh/setup-uv@36300bab3f61b84e19f32b6bd26b7897f3c7e951   # v10.4.2
      - working-directory: section-16-capstone/python
        env:
          DESK_MODEL: claude
          ANTHROPIC_API_KEY: ${{ secrets.ANTHROPIC_API_KEY }}
        run: uv run evals.py --baseline ../data/live-baseline.json
```

In the cloud, the same command runs as a scheduled job next to the desk: an **Azure Container Apps job** with
`--trigger-type Schedule --cron-expression "0 6 * * *"`, or an **EventBridge Scheduler** rule that starts an **ECS task
on Fargate**. Both bill per run; set a budget alert first.

When the gate fails, you need a way to stop the desk without a deploy: `DESK_KILL_SWITCH=1`, the same switch as the gate's runtime layer.
From the next ticket the desk answers "Our assistant is paused right now" and hands every ticket to a person, with no
model call (`test_the_kill_switch_pauses_the_desk_without_a_model_call`). In the cloud it's a feature flag. Turn it
off when the live gate passes again.

Next, the trade-off memo explains all of this on one page for the shop's owner.
