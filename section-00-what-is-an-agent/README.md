# 0 · What an agent is

Read with: [What an AI agent actually is](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-00-what-is-an-agent)

By the end of this section both languages run on your machine, and you've watched an agent work a real ticket.

## What an agent is

A language model on its own can only write text. Ask it about an order and it writes something that sounds right,
but it has never seen the order.

An **agent** is a model that can also use **tools**: functions you write, like "look up an order" or "issue a
refund". When the model needs a fact or wants to act, it asks your code to run a tool, reads the result, and decides
what to do next. It keeps going round that **loop** until it has an answer.

```
              ┌───────────────────── the loop ─────────────────────┐
              │                                                    │
 the ticket ─►│  1. the model reads everything so far              │
              │                                                    │
              │  2. it either answers ─────────────────────────────┼─► the customer
              │     or asks for a tool: lookup_order(3141)         │
              │                                                    │
              │  3. YOUR code runs the tool, or refuses to         │
              │                                                    │
              │  4. the result is added to what the model reads ───┤
              │                          and it goes round again   │
              └────────────────────────────────────────────────────┘
```

The model never touches the shop's systems. It can only ask. Step 3 is ordinary code that you write, and it is where
every check in this course lives.

A model, some tools, a loop. The rest of the course is about making that loop safe enough to put in front of
customers.

## The ticket

Ladle & Loom is a small online shop for kitchen ceramics and linen (made up for this course). This arrives:

> Order 3141 arrived cracked. I'd like a refund please.

Looking up the order and reading the policy change nothing. The refund moves money and can't be taken back. So the
agent in this course looks things up on its own and stops before the refund until a person says yes.

## Run it

### 1. Install the tools

| Tool | Version | Check |
|---|---|---|
| Python | 3.15 or newer | `python3 --version` |
| [uv](https://docs.astral.sh/uv/) (Python package manager) | any recent | `uv --version` |
| [.NET SDK](https://dotnet.microsoft.com/download) | 11 | `dotnet --version` |
| An editor | VS Code, Rider, PyCharm | |

You only need one language. Install both if you want to compare them side by side.

### 2. Check your setup (offline)

```bash
cd section-00-what-is-an-agent/python && uv run check_setup.py     # Python
cd section-00-what-is-an-agent/csharp && dotnet run                # C#
```

```
✓ Python 3.15.2
✓ anthropic SDK 2.25.0
• ANTHROPIC_API_KEY not set: offline mode
Ready.
```

C# prints the same lines with `.NET 11.0.0` and `Anthropic SDK 13.25.0.0`. Your versions may be newer.

### 3. Watch the agent work the ticket

The loop itself is section 1's code. Run it now to see the whole thing once:

```bash
cd section-01-checks-in-code/python && uv run main.py     # or: cd section-01-checks-in-code/csharp && dotnet run
```

```
→ tool_use  lookup_order {"order_id":3141}
← result    Order 3141: Ceramic pour-over set, total $64.50. Status: Delivered yesterday. Customer says it arrived cracked.
→ tool_use  get_refund_policy {}
← result    Items damaged in transit get a full refund within 30 days of delivery. The refund amount must equal the order total.
→ tool_use  issue_refund {"order_id":3141,"amount":64.5}
  ✗ refused   issue_refund {"order_id":3141,"amount":64.5} (no one at a terminal to approve it)
← result    [error] This action wasn't approved. Don't retry; tell the customer a person will follow up.

Agent:    I can't issue that refund right now. A person from our team will follow up today.
```

(Shortened: the run also prints the ticket, the audit log and an estimated cost.)

The model looked up the order, read the policy and asked for the right refund. Nobody was there to approve it, so the
refund didn't happen and the customer got an honest answer. The "model" here is a scripted stand-in that follows a
fixed path, so the run is free and the same every time. Every section works that way first.

### 4. Add an API key (optional)

Only when a lesson asks for one:

1. Create a key in the [Claude Console](https://platform.claude.com/). Give the workspace a spend limit.
2. At the repo root: `cp .env.example .env`, then paste the key after `ANTHROPIC_API_KEY=`.
3. `.env` is in `.gitignore`. Never commit it, and never paste a key into code.

```bash
uv run check_setup.py --live      # Python
dotnet run -- --live              # C#
```

```
✓ ANTHROPIC_API_KEY is set
✓ claude-haiku-5-5 replied: 'setup works' (19 in / 5 out tokens)
Ready.
```

That's one call to the cheapest model: a fraction of a cent.

## The code

| File | What it does |
|---|---|
| `python/check_setup.py`, `csharp/Program.cs` | Checks the language version and the SDK, and with `--live` makes one call |
| `python/pyproject.toml`, `csharp/CheckSetup.csproj` | The SDK version, pinned |

The live call is short, but it already has two habits the whole course keeps. It gives the model room to think
(the 5.5 models think before they answer, and thinking counts against `max_tokens`), and it only trusts the text if
the model finished (Python, trimmed):

```python
message = anthropic.Anthropic().messages.create(
    model=model,
    max_tokens=2_000,                       # thinking counts too: 50 can come back empty
    output_config={"effort": "low"},
    messages=[{"role": "user", "content": "Reply with exactly: setup works"}],
)
if message.stop_reason != "end_turn":       # cut off at max_tokens is not an answer
    print(f"✗ the call stopped early (stop_reason: {message.stop_reason})")
    return 1
```

C# reads the same field: `message.StopReason`.

## Why the course is set up this way

| Decision | Why |
|---|---|
| Every section runs on a scripted stand-in first, a real model second | It is free and prints the same thing every run, so a change in the output comes from your change |
| The agent looks things up on its own and stops before a refund | Reading changes nothing. A refund moves money and can't be taken back |
| SDK versions are pinned | The code you run is the code that was tested |
| Every model call gets room to think, and the text is used only if the model finished | Thinking counts against `max_tokens`, and a reply that was cut off is not an answer |
| The API key lives in `.env` and is optional | Nothing in the course needs a key to run, and a key is a bill and a secret |

## What to leave for later

Don't add an API key until a lesson needs it. Every section runs offline, and a key adds a bill and a secret to look
after. And you don't need both languages: use the one you ship in.

## Try it

- Run the live check with no key. It stops with a ✗ line before any call goes out. Every live run in the course does
  the same.
- Compare the SDK version the check prints with the pin in `pyproject.toml` or `CheckSetup.csproj`. They match: that's
  what a pinned version means.
- Run `uv tree` in `python/` to see every package the check pulled in, and which one asked for it.

## On Azure and AWS

The course runs locally. In a cloud account these do the same jobs (checked 2026-12-06; names change, so follow the
link):

| Here | Azure | AWS |
|---|---|---|
| A Claude API key in `.env` | [Claude in Microsoft Foundry](https://learn.microsoft.com/en-us/azure/foundry/foundry-models/how-to/use-foundry-models-claude) (needs a paid subscription) | [Claude in Amazon Bedrock](https://docs.aws.amazon.com/bedrock/latest/userguide/model-parameters-claude.html) |
| Keeping the key safe | [Key Vault](https://learn.microsoft.com/en-us/azure/key-vault/general/overview), read through a [managed identity](https://learn.microsoft.com/en-us/entra/identity/managed-identities-azure-resources/overview) | [Secrets Manager](https://docs.aws.amazon.com/secretsmanager/latest/userguide/intro.html), read through an IAM role |

Next: [section 1, checks in code](../section-01-checks-in-code/README.md): the loop line by line, and what happens
when the model asks for the wrong amount.
