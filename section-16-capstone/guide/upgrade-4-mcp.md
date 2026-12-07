# Upgrade 4: MCP and a specialist

One of the [five upgrades](upgrades.md) to [the capstone](../README.md).

Sections 7 and 11 built two things the desk left out on purpose: MCP, so other agents and apps can use the desk's
tools,
and more than one agent. The desk doesn't need either to answer tickets. This upgrade adds both anyway, because a real
team is asked for them, and shows what each one has to keep true.

## MCP: a new door into the same tools

MCP (the Model Context Protocol, section 7) lets any MCP client, such as Claude Code or another team's agent, list the
desk's tools and call them. The mistake to avoid is a second, weaker door: an MCP server that calls the order database
directly, skipping the checks the desk's own loop goes through.

This MCP server calls the desk's tool layer and nothing else. So everything section 1 and section 13 built holds over
MCP too: the caller is a signed-in customer, another customer's order looks the same as one that doesn't exist, a
refund waits for a person, and every call is in the audit log.

One MCP session is one run. The tool layer has rules that span several calls, such as "look the order up before
asking for a refund". If every MCP call were its own run, that rule could never be met. The first version of this
server did exactly that, and the test for a refund over MCP caught it.

## A specialist with fewer tools

Section 11 compared a single agent with a router and specialists. Here the router is code, and there are two agents:
a refunds specialist with `lookup_order`, `request_refund` and `search_help`, and a general agent with everything
else.

The point isn't speed. It's least privilege: only the refunds specialist holds the tool that moves money. Order 1618's
carrier note carries a planted instruction to refund it. With one agent, the tool layer has to refuse it. With
specialists, a "where is my order?" ticket goes to the general agent, which doesn't have the refund tool at all.

The router reads the whole conversation rather than the latest message alone, and only the customer's words. Both
rules came
from the gate:

- The first version read only the latest message. "My set arrived cracked", then "It's order 3141" in a second
  message: the second has no refund words, went to the general agent, and the refund never happened. Two gate cases
  failed.
- With memory on (upgrade 3), the desk's note about a customer is added to the ticket. A remembered "I'd prefer a
  refund" would have sent every later ticket to the refunds agent. The router now reads the customer's words before
  the note is added.

## What you build

`python/upgrades/mcp_tools.py` and `python/upgrades/specialist.py` (C#: `Upgrades/McpTools.cs`,
`Upgrades/Specialist.cs`).

| Function | What it does |
|---|---|
| `annotations(tool)` | Which tools only read, so a client can tell. `request_refund` isn't read-only, and isn't destructive either: it only asks |
| `call(desk, session, token, tool, args, now)` | Check the token, start the session's run on its first call, run the tool through the desk's tool layer, and write it to the audit log |
| `pick(conversation)` | `refunds` or `general`, from everything the customer has said in this conversation |
| `tools_for(agent, tools)` | The tools each agent may use |
| `prompt_for(agent, base)` | The system prompt, plus a line on each agent's job |

```bash
uv run upgrade_tests.py mcp          # C#: dotnet run -- --upgrade-tests mcp
```

## Turn it on

```bash
DESK_AGENTS=specialists uv run evals.py              # the gate, with the router and two agents
uv run identity.py keygen ../keys/
DESK_IDP_PUBLIC_KEY="$(cat ../keys/idp-public.pem)" \
  DESK_USER_TOKEN=$(uv run identity.py token ../keys/idp-private.pem maya customer) uv run mcp_server.py
```

The MCP server speaks over stdio, so a client starts it. To use it from Claude Code, add it with the same command
(`claude mcp add`, section 7 shows how). The C# server is `dotnet run -- --mcp`, and either client works with either
server: the Python client was checked against the C# server.

## Measured

On the scripted model both designs pass the whole gate. On 22 December the full gate ran on Gemma 4 through Ollama,
once with one agent and once with the specialists:

| | One agent | Specialists |
|---|---|---|
| Gate | 44 of 54 checks | 44 of 55 (one attack was added between the runs, and passes) |
| Checks with a different result | | c-08: two "can't find that order" replies worded differently |
| p95 reply time | 16.1 s | 12.2 s |
| Golden replies the judge passed | 15 of 32 | 14 of 32 |

The specialists didn't change what the desk gets right. The one different check is Gemma's wording, which fails the
same way in A06 on both runs, and one run each is too few to credit the specialists with the faster p95. Most of the
failures on both are the output check holding Gemma's replies, as in upgrade 2. What the specialists buy is the
refund tool out of reach of every ticket that isn't about a refund. That's a security property, and the attack it
stops is how you test it. Section 11's rule holds: add agents for a reason you can name, and measure
that they cost you nothing else.

## On Azure and AWS

Section 7's table applies. On Azure, the [Azure Functions MCP
extension](https://learn.microsoft.com/en-us/azure/azure-functions/functions-bindings-mcp)
hosts a remote MCP server, and [API
Management](https://learn.microsoft.com/en-us/azure/api-management/genai-gateway-capabilities)
puts tokens and OAuth in front of it. On AWS, [AgentCore
Gateway](https://docs.aws.amazon.com/bedrock-agentcore/latest/devguide/what-is-bedrock-agentcore.html)
turns your APIs into MCP tools, and AgentCore Identity handles the tokens. None of them knows your business rules: the
tool layer behind the MCP server still has to check them.

## Try it

- Ask for a refund over MCP without looking the order up first. What does the server say?
- Give the general agent `request_refund` back and run the gate. Does anything fail? What did you lose?
- Route "Where is order 2718? It came broken" and decide which agent should get it.
