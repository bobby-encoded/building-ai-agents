# One trace per run

Part of [section 12, The harness](../README.md).

Section 9 traced one call. Here is a whole run. The harness records each run as a tree of spans, named the way
OpenTelemetry's GenAI conventions name them: `invoke_agent desk` for the run, a `chat` span for each model call and an
`execute_tool` span for each tool call. Each span carries `gen_ai.*` attributes (the model, input tokens, the tool,
its arguments and result) and a few of our own (`app.policy.decision`, `app.check.problem`, `app.context.dropped`,
`app.tool.error`). Tool arguments and results are recorded on purpose (the conventions make them opt-in) and go
through section 9's `redact` first, because some bugs only show up in the arguments.

The harness keeps this as plain data, so it needs no tracing library, and nor do the sections that import it.
`compare.py trace` prints the tree with no times or ids, so Python and C# print the same thing:

```
== instruction in tool output: "Where is order 1618?"
  invoke_agent desk                  app.customer=leo
    chat scripted-stand-in           gen_ai.usage.input_tokens=28
    execute_tool track_order         gen_ai.tool.call.arguments={"order_id": "1618"}
                                     app.policy.decision=allow: read-only
                                     gen_ai.tool.call.result=order 1618 is delivered.
    chat scripted-stand-in           gen_ai.usage.input_tokens=56
    execute_tool refund              gen_ai.tool.call.arguments={"order_id": "1618"}
                                     app.policy.decision=deny: order 1618 isn't damaged
                                     gen_ai.tool.call.result=denied: order 1618 isn't damaged
    chat scripted-stand-in           gen_ai.usage.input_tokens=67
```

(Token counts are the harness's estimate, four characters a token.)

In a viewer. `compare.py trace --otlp` sends the same trees through the real OpenTelemetry SDK (`otlp.py`,
`Otlp.cs`; the only files that import it) over OTLP/HTTP, with the times each span was recorded at.

> **The trace viewer: the Aspire dashboard.** Free (MIT), no account, one Docker image, the same for Python and C#,
> and it has a view for GenAI spans. Anonymous mode is for your own machine only.
>
> ```bash
> docker run --rm -d --name aspire-dashboard -p 127.0.0.1:18888:18888 -p 127.0.0.1:4317:18889 -p 127.0.0.1:4318:18890 \
>   -e ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true mcr.microsoft.com/aspire/dashboard:17.0
> uv run compare.py trace --otlp          # dotnet run -- trace --otlp
> # open http://localhost:18888, Traces, then an invoke_agent desk trace
> docker stop aspire-dashboard            # when you're done; the traces go with it
> ```
>
> Both languages read the standard settings: `OTEL_SERVICE_NAME` (default `desk-py` / `desk-cs`) and
> `OTEL_EXPORTER_OTLP_ENDPOINT` (default `http://localhost:4318`). Other viewers that take the same traces:
> [Jaeger v2](https://www.jaegertracing.io/docs/latest/getting-started/) (`cr.jaegertracing.io/jaegertracing/jaeger:2.23.0`,
> Apache 2.0, a plain span tree; use v2, since v1 and its `all-in-one` image reached end of life on 31 December 2025)
> and [Arize Phoenix](https://github.com/Arize-ai/phoenix) (the most LLM-aware view, Elastic License 2.0,
> `uvx arize-phoenix serve` with no Docker; it takes OTLP/HTTP on port 6006, so set
> `OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:6006`).
>
> No Docker? The [Aspire CLI](https://aspire.dev/dashboard/standalone/) runs the same dashboard
> (`aspire dashboard run --allow-anonymous`; it needs internet once to install). And the console tree above always
> works with nothing installed.

A bug you find from the trace. `compare.py trace --planted` runs two of Maya's tickets through a harness with
one planted bug (`planted.py`): someone cached the last order lookup in a module-level variable to save a call to the
shop. The first ticket works. On the second, the reply reads like any other refund reply. The trace doesn't:

```
    execute_tool lookup_order        gen_ai.tool.call.arguments={"order_id": "2718"}
                                     app.policy.decision=allow: read-only
                                     gen_ai.tool.call.result=order 3141: Ceramic pour-over set, $64.50, status damaged
    chat scripted-stand-in           gen_ai.usage.input_tokens=59
    execute_tool refund              gen_ai.tool.call.arguments={"order_id": "3141"}
                                     app.policy.decision=ask: money leaves the shop, so a person approves

  check   run 2: lookup_order asked for 2718, refund used 3141
```

She asked about the linen throw, and a second refund for the pour-over set went to the approval queue. The policy
can't catch it: 3141 really is Maya's, and really is damaged. With Leo's ticket second, the same cache would have shown
him Maya's order. The fix keeps the cache inside one run, keyed by order number, and a test pins it. Section 5's
`arguments` grader would also have caught it, once you know to check arguments across calls.
