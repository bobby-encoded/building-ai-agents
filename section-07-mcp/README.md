# 7 · MCP

Read with: [MCP](https://bobbyencoded.com/blog/2026/12/06/building-ai-agents-07-mcp)

## One server instead of three copies

So far the tools live inside the agent's own code. That stops working the day a second app needs them. The Model
Context Protocol puts tools in a separate server that any agent, IDE or chat app can connect to, so you write each
tool once, with its rules inside it.

## Three places need the refund tool

Ladle & Loom wants its refund tool in the support agent, in a help-centre chat and in Claude Code. Three copies means
one of them eventually forgets the "amount must equal the order total" check. This section moves the tools into one
MCP server, in Python and C#, with the rules inside.

## The server you build

So far, our tools lived inside the agent's code. The **Model Context Protocol (MCP)** moves them out into
a **server** that any agent, IDE or chat app can use: write Ladle & Loom's support tools once, and Claude
Code, Claude Desktop or your own agent can all call them.

| Topic | Files |
|---|---|
| A server in Python | `python/server.py` |
| The same server in C#, and clients in both languages | `csharp/server/`, `python/client.py`, `csharp/client/` |
| A real host and a real model: Claude Code, or a local model | `mcp.example.json`, `client.py --ask` |
| Trust boundaries, auth and blast radius | `issue_refund`, `--http` with `MCP_TOKEN`, `make_token.py`, `--bench` |

This course uses MCP spec [2026-07-28](https://modelcontextprotocol.io/specification/2026-07-28/changelog) through
the official SDKs. It's stateless: no handshake and no sessions; a client can ask a server what it supports with
`server/discover`. Older servers still answer through the old `initialize` handshake, and the SDKs handle both.

## The three things a server offers

| | Who decides when it's used | Ladle & Loom example |
|---|---|---|
| **Tools** | the **model** | `lookup_order`, `get_refund_policy`, `issue_refund` |
| **Resources** | the **application** (host) | `support://policies/refund` |
| **Prompts** | the **user** (often a slash command) | `handle_ticket` |

Tools carry **annotations**: `readOnly`, `destructive`, `idempotent`. They're hints the host uses, for example
to ask a person before running `issue_refund`.

## Run it

Build the C# server once first: the clients start it with `--no-build` so it starts fast. (The tests build it
for you if you forget.)

```bash
cd section-07-mcp/csharp/server
dotnet build

# Python client, against either server (no model, no key: this is how you test a server)
cd ../../python
uv run client.py
uv run client.py --server csharp
uv run client.py --bench            # start-up time, time per call, size of the tool list
uv run tests.py                     # every rule, on both servers, over stdio and over HTTP

# C# client, against either server
cd ../csharp/client
dotnet run
dotnet run -- --server python
dotnet run -- --test

# Both servers write one audit line to stderr for every call, refusals too ("[audit] refused issue_refund: ...").
# That's the rules working; the tests hide those lines and check each refusal in the output instead. --bench hides
# them too. Run client.py to see them.

# A model using the tools
uv run client.py --ask "Order 3141 arrived cracked, refund please" --local   # local model via Ollama: free, no key
uv run client.py --ask "Order 3141 arrived cracked, refund please"           # Claude (needs ANTHROPIC_API_KEY)
dotnet run -- --ask "Order 3141 arrived cracked, refund please" --local      # the same from C#
```

`--local` uses `LOCAL_MODEL` (default `gemma4:e4b-it-q4_K_M`; `ollama pull` it once) at `LOCAL_BASE_URL` (default
`http://127.0.0.1:11434/v1`). Refunds need a person's yes: in a terminal the client asks you; with no terminal it
says no, unless you set `AUTO_APPROVE=1` on purpose.

Both clients print the protocol version they agreed with the server on the first line (`CONNECTED
ladle-and-loom-support 1.0.0, MCP protocol 2026-07-28`). Each client prints the same thing against each server. The
only difference between the two servers is how each SDK words an error ("Error executing tool…" in Python, "An error
occurred invoking…" in C#): same protocol, different libraries.

## A real host and a real model

From the repo root:

```bash
claude mcp add ladle-and-loom -- uv run --quiet --directory section-07-mcp/python server.py
```

Or copy `mcp.example.json` to `.mcp.json` at the repo root. Its paths are relative to the repo root, so start
Claude Code there (or make them absolute). Then ask Claude Code
"look up order 3141": it lists the server's tools, calls `lookup_order`, and asks you before `issue_refund`.
Claude Code needs an account. With no account and no key, `--ask ... --local` shows the same thing with a model on
your own machine. A run with `gemma4:e4b-it-q4_K_M` (piped, so no terminal to approve in; output varies run to run):

```
customer: Order 3141 arrived cracked. Yes, I confirm: issue the refund for the full order total now.   (local model: gemma4:e4b-it-q4_K_M)
  lookup_order({"order_id": 3141}) -> Order 3141: Ceramic pour-over set, total $64.50. Status: Delivered yesterday. Damaged in transit.
  get_refund_policy({}) -> Items damaged in transit get a full refund within 30 days of delivery. In-transit orders can't be refunded until delivered. Card refunds take 5-7 business days. One refund per order.
  (no terminal to ask in: issue_refund not approved. Set AUTO_APPROVE=1 to approve without asking)
  issue_refund({"amount": 64.5, "order_id": 3141}) -> Not approved: no person was there to ask. Don't retry it.
agent: I have processed your request, but the refund could not be finalized because manual approval is required for this type of transaction. ...
```

The reason the client sends back says nobody was asked, so the model can't tell the customer a person said no. Across
five runs of this prompt from the Python client, four called `issue_refund` and one stopped to ask the customer to
confirm first (a C# run did the same). One of the four told the customer it had "submitted the request", which it
hadn't: what the model says about an action still needs checking against what the tools did.

The live clients only treat a reply as the answer when the model says it's finished (`end_turn` from Claude,
`stop` from an OpenAI-style API). A reply cut off at `max_tokens`, or a refusal, prints `stopped: ...` instead.
The Claude clients send `max_tokens` 16,000, section 1's number for an agent loop: the model thinks before it calls
a tool, and the thinking counts.

## Trust boundaries

- The server enforces the rules. `issue_refund` refuses an order that isn't damaged, a wrong amount, and a
  second refund, whatever the model or the prompt says. A prompt can be talked out of a rule; code can't.
- Annotations are hints, not security. A malicious or buggy client can ignore `destructive=True`. The
  approval belongs in the host you control, and the hard limits belong in the server.
- stdio vs HTTP. A stdio server runs as a child process with your user's permissions: only install servers
  you trust. An HTTP server is a network service, so both servers here refuse to start `--http` without
  `MCP_TOKEN` and answer 401 to any request without `Authorization: Bearer <token>`:

  ```bash
  MCP_TOKEN=pick-a-long-random-string uv run server.py --http          # or: dotnet run -- --http in csharp/server
  MCP_TOKEN=pick-a-long-random-string uv run client.py --server http   # MCP_URL defaults to http://127.0.0.1:8000/mcp
  ```

  A shared token is the smallest version of the idea. A real deployment gets its tokens from an identity provider
  (OAuth; the MCP spec describes how a client discovers and gets one), often checked at a gateway, with each client
  given the narrowest scope it needs.
- Issued for this server, with this scope, never passed on. A shared token only proves "I know the secret". A
  remote server needs three more answers: was this token issued for me (its audience), what may it do (its scope),
  and is it still valid (its expiry). The spec is blunt: "MCP servers **MUST NOT** accept any tokens that were not
  explicitly issued for the MCP server"
  ([security best practices](https://modelcontextprotocol.io/specification/2026-07-28/basic/security_best_practices)).
  A server that takes any token that looks valid, or forwards the user's token on to another API (the spec calls
  that "token passthrough" and forbids it), becomes a confused deputy: a token meant for one service gets used on
  another. So both servers also accept a signed test token with three claims, `aud`, `scope` and `exp`:

  ```bash
  export MCP_TOKEN=pick-a-long-random-string        # the server's key
  uv run server.py --http &                         # or: dotnet run -- --http in csharp/server (stop it when done)

  # the client sends whatever is in MCP_TOKEN as its bearer token, so give it a signed one
  MCP_TOKEN=$(uv run make_token.py --aud billing-api) uv run client.py --server http
  #   refused: HTTP 401 invalid_token: token was not issued for this server
  MCP_TOKEN=$(uv run make_token.py --scope orders:read) uv run client.py --server http
  #   lookup_order({"order_id": 3141}) -> [ok] Order 3141: Ceramic pour-over set, total $64.50. ...
  #   issue_refund({"order_id": 3141, "amount": 64.5}) -> [refused] HTTP 403 insufficient_scope: issue_refund needs the refunds:write scope
  MCP_TOKEN=$(uv run make_token.py --scope "orders:read refunds:write") uv run client.py --server http   # every rule as before
  ```

  The token is `base64url(claims).base64url(HMAC-SHA256 signature)`, made by `make_token.py` (or
  `dotnet run -- token --scope orders:read` in `csharp/server`, same format) and signed with `MCP_TOKEN` as the key,
  so no JWT library is needed. The server checks the signature, then that `aud` is `ladle-and-loom-mcp` (401), then
  `exp` (401 once it has run out), then, for `issue_refund` only, that `scope` includes `refunds:write` (403,
  `insufficient_scope`). Here the server and `make_token.py` share the key, standing in for an identity provider; a
  real server checks tokens its provider signed. The plain `MCP_TOKEN` still works as a full-access token for the
  simple case above. `uv run tests.py` checks each refusal on both servers.
- A tool list from someone else's server is untrusted text. The model reads every tool's name and description
  and does what they say. A server you didn't write can hide instructions in there, and its annotations can lie:
  the spec says clients "**MUST** consider tool annotations to be untrusted unless they come from trusted servers"
  ([tools](https://modelcontextprotocol.io/specification/2026-07-28/server/tools)). Read a server's tool list before
  you connect it, and keep the hard limits in tools you control.
- What the transport costs. Three runs of `--bench` from the Python client on one machine gave these ranges
  (yours will differ):

  | | start + connect | one tool call | tool list sent to the model |
  |---|---|---|---|
  | Python server, stdio | about 470-710 ms | about 1.5-1.9 ms | about 540 tokens |
  | C# server, stdio | about 1,240-1,560 ms | about 0.5-1.3 ms | about 380 tokens (400 as the C# client counts it) |
  | Python server, HTTP (already running) | about 30-60 ms | about 2-3.5 ms | about 540 tokens |

  A tool call costs a millisecond or two either way, next to a model call that takes seconds, so latency is rarely
  the reason to pick a transport: pick stdio for a tool on your own machine and HTTP for a shared service. The
  number that adds up is the tool list. Every tool's name, description and schema go to the model on every call,
  so a server with 40 tools can cost thousands of tokens before the customer has said a word.
- Blast radius. One server per system and per permission level. A read-only order server and a separate
  refund server with its own credentials limit what a confused or hijacked agent can do.
- Audit everything. Both servers write one line to stderr for every lookup, refund and refusal (stdout belongs to
  the protocol). A refusal is the rules working, so it gets one line, not a stack trace.

## Why the rules live in the server

| Decision | Why |
|---|---|
| Tools move to a server only when a second host needs them | One agent calling three functions is simpler without a protocol in between |
| The rules live inside the tools on the server | A prompt can be talked out of a rule. Code can't, and every client gets the same rule |
| Annotations such as `destructive` are treated as hints | A buggy or hostile client can ignore them, so approval belongs in the host you control |
| An HTTP server refuses to start without a token and answers 401 without one | It is a network service, and anyone who can reach it can call the tools |
| Only install stdio servers you trust | They run as a child process with your user's permissions |
| What the model says it did is checked against what the tools did | In one local run the model told the customer it had "submitted the request" when it hadn't |

## When a function call is enough

One agent in one codebase calling three functions doesn't need MCP. A plain function call is simpler, faster to
debug, and has no process to start. Reach for a server when a second host needs the same tools (an IDE, another
team's agent, another language). If you kept the rules inside the tools, the move later is mostly cut and paste.

## Try it

Add a fourth tool, `cancel_order`, to both servers: allowed only while an order is in transit, marked destructive.
Add its calls to the tour, run `uv run tests.py`, and check that both servers refuse to cancel 3141 (already
delivered). Then run `--bench` and see how much the tool list grew.

## On Azure and AWS

You built this by hand so you know what it does. In a cloud account, these do the same job
(checked 2026-12-06; names change, so check the link):

| Built here | Azure | AWS |
|---|---|---|
| A remote MCP server for the shop's tools | the [Azure Functions MCP extension](https://learn.microsoft.com/en-us/azure/azure-functions/functions-bindings-mcp) | [AgentCore Gateway](https://docs.aws.amazon.com/bedrock-agentcore/latest/devguide/what-is-bedrock-agentcore.html): your APIs and Lambda functions as MCP tools |
| Tokens and OAuth in front of it | [API Management](https://learn.microsoft.com/en-us/azure/api-management/genai-gateway-capabilities): exposes REST APIs as MCP servers, with OAuth through its credential manager | AgentCore Identity: OAuth, and on-behalf-of token exchange |

What stays yours on any cloud: the rules inside `issue_refund`, checking that a token was issued for this server,
and which servers you trust at all.

Next: [section 8, human in the loop](../section-08-human-in-the-loop/README.md).
