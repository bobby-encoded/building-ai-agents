# Four ways context fails

Part of [section 12, The harness](../README.md).

It starts with four ways to fill the window. The second half is about what goes wrong when the wrong things are in it.
The four failure modes are named by Drew Breunig, ["How Long Contexts
Fail"](https://www.dbreunig.com/2025/06/22/how-contexts-fail-and-how-to-fix-them.html) (22 June 2025). See also
Anthropic, ["Effective context engineering for AI
agents"](https://www.anthropic.com/research/effective-context-engineering-for-ai-agents) (29 Sep 2025), and OpenAI's
cookbook ["Context Engineering - Short-Term Memory Management with
Sessions"](https://developers.openai.com/cookbook/examples/agents_sdk/session_memory) (9 Sep 2025). The definitions
below are in our words.

| Mode | What happens | Fix | Already taught in |
|---|---|---|---|
| Poisoning | A wrong fact gets into the context and is repeated from then on | Validate: facts come from tools, not from earlier turns | 1 (tools check), 9 (untrusted text is data), 10 (what `remember` refuses, lessons a person reviews) |
| Distraction | A long history pulls the model off the current request | Compact | 10 (window and summary), 12 (compaction, notes) |
| Confusion | Too many tools, or material that doesn't matter, hurt its choices | Curate | 1 (tool design), 11 (each specialist gets only its tools) |
| Clash | Two pieces of context disagree | Prune what's been replaced | 3 (re-index a changed article, versioned citations) |

`compare.py failures` shows each one on a Ladle & Loom ticket, before and after its fix. The stand-in is scripted to
fail each way every time, so the fix is easy to see; a real model fails these ways some of the time.

```
== poisoning: an earlier turn says the refund is $46.50; order 3141's total is $64.50
  ticket  "Any news on the refund for order 3141? How much will it be?"
  before  ✗ Your refund of $46.50 for order 3141 is waiting for approval.   (the order total is $64.50)
  fix     validate: amounts come from lookup_order in this run; earlier turns lose theirs
  after   ✓ Your refund of $64.50 for order 3141 is waiting for approval.

== confusion: 30 tools offered (1,674 tokens in every call)
  ticket  "Order 3141 arrived cracked. Can I get a refund?"
  before  ✗ refund_lookup_legacy   (called refund_lookup_legacy)
  fix     curate: the 5 tools a refund ticket needs (277 tokens)
  after   ✓ lookup_order → refund
```

Three of the four fixes send less than before. Anthropic's post puts it as "finding the smallest possible set of
high-signal tokens that maximize the likelihood of some desired outcome." Less context often works better.

On a real model. `compare.py rot --local` asks Gemma five tickets with more and more filler chat before them, then
with more and more tools offered, and grades the first move (the right tool, with the right order number). The same
adapter holds the model to a 4,000-token window on purpose, so this mode talks to Ollama's own API and raises the
window (`num_ctx`) to 32,768 tokens; it says so when it runs. One run of `gemma4:e4b-it-q4_K_M` on
2026-12-06 (`uv run compare.py rot --local`; `dotnet run -- rot --local` printed the same rows, with different
timings):

```
  History grows (5 tools offered)
  0 tokens of earlier chat     5/5   about 291 prompt tokens a call, 119 s
  2,000 tokens of earlier chat 5/5   about 2,973 prompt tokens a call, 90 s
  8,000 tokens of earlier chat 5/5   about 11,003 prompt tokens a call, 158 s
  16,000 tokens of earlier chat 5/5   about 21,721 prompt tokens a call, 180 s

  Tools grow (no earlier chat)
  5 tools                      5/5   about 291 prompt tokens a call, 120 s
  15 tools                     5/5   about 801 prompt tokens a call, 123 s
    ✗ Order 3141 arrived cracked, can I get a refund?  refund_estimate(3141)
    ✗ Where is order 2718?                             no tool call
    ✗ How much did I pay for order 1414?               no tool call
    ✗ Has order 1618 been delivered yet?               no tool call
  30 tools                     1/5   about 1,527 prompt tokens a call, 113 s
```

The history sizes are the filler's size by our four-characters-a-token estimate; the prompt tokens are what Ollama
counted. Honestly: a longer history didn't hurt here. Up to about 21,700 tokens of unrelated chat, Gemma still made
the right first move on all five tickets. That filler is small talk with no order numbers in it, the easiest kind to
ignore; chat about other orders might go differently. More tools did hurt: with 30 on offer it got one of five. It
picked the look-alike `refund_estimate` once and answered three tickets without calling any tool. Breunig's post cites
a similar result for a small Llama model, which failed with 46 tools and succeeded with 19. One run on one model is a
hint, not a benchmark; run it on yours.
