from __future__ import annotations

import asyncio
import json
import os
import sys
import time
import urllib.request
from pathlib import Path
from typing import Any

from mcp import Client
from mcp.client.stdio import StdioServerParameters, stdio_client
from mcp.client.streamable_http import streamable_http_client
from mcp.shared._httpx_utils import create_mcp_http_client
from mcp.shared.exceptions import MCPError
from mcp.types import CallToolResult, TextContent, Tool

HERE = Path(__file__).resolve().parent


def server() -> Any:
    choice = sys.argv[sys.argv.index("--server") + 1] if "--server" in sys.argv else "python"
    if choice == "csharp":
        return StdioServerParameters(command="dotnet",
                                     args=["run", "--no-build", "--project", str(HERE.parent / "csharp" / "server")])
    if choice == "http":
        headers = {"Authorization": f"Bearer {os.environ.get('MCP_TOKEN', '')}"}
        http = create_mcp_http_client(headers=headers)
        http.event_hooks["response"].append(note_refusal)
        return streamable_http_client(os.environ.get("MCP_URL") or "http://127.0.0.1:8000/mcp", http_client=http)
    return StdioServerParameters(command=sys.executable, args=[str(HERE / "server.py")])


REFUSED: list[str] = []


async def note_refusal(response: Any) -> None:
    if response.status_code in (401, 403):
        await response.aread()
        try:
            body = response.json()
        except ValueError:
            body = {}
        REFUSED.append(f"HTTP {response.status_code} {body.get('error', '')}: {body.get('error_description', '')}")


def text_of(result: CallToolResult) -> str:
    return " ".join(b.text for b in result.content if isinstance(b, TextContent))


def hints(tool: Tool) -> str:
    a = tool.annotations
    return f"readOnly={a.read_only_hint}, destructive={a.destructive_hint}" if a else "no annotations"


async def call(client: Client, name: str, args: dict[str, Any]) -> None:
    try:
        result = await client.call_tool(name, args)
    except MCPError:
        if not REFUSED:
            raise
        print(f"  {name}({json.dumps(args)}) -> [refused] {REFUSED.pop()}")
        return
    print(f"  {name}({json.dumps(args)}) -> [{'error' if result.is_error else 'ok'}] {text_of(result)}")


async def tour() -> None:
    async with Client(server()) as client:
        info = client.server_info
        print(f"CONNECTED  {info.name} {info.version}, MCP protocol {client.protocol_version}")
        print("TOOLS (the model calls these)")
        for tool in (await client.list_tools()).tools:
            params = ", ".join(tool.input_schema.get("properties", {}))
            print(f"  {tool.name}({params})  {hints(tool)}")
        print("RESOURCES (the app loads these)")
        for res in (await client.list_resources()).resources:
            print(f"  {res.uri}  {res.mime_type}")
        print(f"  read -> {(await client.read_resource('support://policies/refund')).contents[0].text[:60]}...")
        print("PROMPTS (the user picks these)")
        for prompt in (await client.list_prompts()).prompts:
            print(f"  {prompt.name}({', '.join(a.name for a in prompt.arguments or [])})")
        rendered = await client.get_prompt("handle_ticket", {"ticket": "Order 3141 arrived cracked."})
        print(f"  get -> {rendered.messages[0].content.text.splitlines()[0]}")
        print("CALLS (every rule is enforced by the server)")
        await call(client, "lookup_order", {"order_id": 3141})
        await call(client, "issue_refund", {"order_id": 2718, "amount": 119.0})
        await call(client, "issue_refund", {"order_id": 3141, "amount": 10.0})
        await call(client, "issue_refund", {"order_id": 3141, "amount": 64.5})
        await call(client, "issue_refund", {"order_id": 3141, "amount": 64.5})
        await call(client, "lookup_order", {"order_id": 9999})


async def bench(calls: int = 50) -> None:
    started = time.perf_counter()
    target = server()
    with open(os.devnull, "w") as quiet:
        if isinstance(target, StdioServerParameters):
            target = stdio_client(target, errlog=quiet)
        async with Client(target) as client:
            connected = time.perf_counter()
            tools = (await client.list_tools()).tools
            listing = json.dumps([t.model_dump(mode="json", exclude_none=True) for t in tools])
            await client.call_tool("lookup_order", {"order_id": 3141})
            t0 = time.perf_counter()
            for _ in range(calls):
                await client.call_tool("lookup_order", {"order_id": 3141})
            per_call = (time.perf_counter() - t0) / calls
    print(f"BENCH  {client_label()}")
    print(f"  start + connect   {(connected - started) * 1000:.0f} ms")
    print(f"  lookup_order      {per_call * 1000:.2f} ms per call (mean of {calls})")
    print(f"  tool list         {len(listing)} characters, about {len(listing) // 4} tokens on every model call")


def client_label() -> str:
    choice = sys.argv[sys.argv.index("--server") + 1] if "--server" in sys.argv else "python"
    return "a server over HTTP" if choice == "http" else f"{choice} server over stdio"



NO_ONE_TO_ASK = "Not approved: no person was there to ask. Don't retry it."
REJECTED = "A person rejected this call. Don't retry it."


def approve(name: str, args: dict[str, Any]) -> str:
    if os.environ.get("AUTO_APPROVE") == "1":
        print(f"  (auto-approved {name}: AUTO_APPROVE=1)")
        return ""
    if not sys.stdin.isatty():
        print(f"  (no terminal to ask in: {name} not approved. Set AUTO_APPROVE=1 to approve without asking)")
        return NO_ONE_TO_ASK
    return "" if input(f"  Approve {name}({json.dumps(args)})? [y/N] ").strip().lower() == "y" else REJECTED


async def run_tool(client: Client, destructive: set[str], name: str, args: dict[str, Any]) -> tuple[str, bool]:
    refused = approve(name, args) if name in destructive else ""
    if refused:
        output, is_error = refused, True
    else:
        result = await client.call_tool(name, args)
        output, is_error = text_of(result), bool(result.is_error)
    print(f"  {name}({json.dumps(args)}) -> {output}")
    return output, is_error


STOPPED = {"max_tokens": "the reply hit max_tokens and was cut off", "refusal": "the model declined to answer",
           "length": "the reply hit the length limit and was cut off", "content_filter": "the reply was filtered"}


def final_line(stop_reason: str | None, text: str) -> str:
    if stop_reason in ("end_turn", "stop_sequence", "stop", None):
        return "agent: " + text
    return f"stopped: {STOPPED.get(stop_reason, stop_reason)}"


async def ask(question: str) -> None:
    import anthropic

    claude = anthropic.AsyncAnthropic()
    async with Client(server()) as client:
        tools = (await client.list_tools()).tools
        claude_tools = [{"name": t.name, "description": t.description or "", "input_schema": t.input_schema} for t in tools]
        destructive = {t.name for t in tools if t.annotations and t.annotations.destructive_hint}
        messages: list[dict[str, Any]] = [{"role": "user", "content": question}]
        print(f"customer: {question}")
        for _ in range(8):
            reply = await claude.messages.create(model=os.environ.get("CLAUDE_MODEL") or "claude-sonnet-5-5",
                                                 max_tokens=16_000, tools=claude_tools, messages=messages)
            messages.append({"role": "assistant", "content": [b.model_dump(exclude_none=True) for b in reply.content]})
            if reply.stop_reason == "pause_turn":
                continue
            if reply.stop_reason != "tool_use":
                print(final_line(reply.stop_reason or "", "".join(b.text for b in reply.content if b.type == "text")))
                return
            results = []
            for use in [b for b in reply.content if b.type == "tool_use"]:
                output, is_error = await run_tool(client, destructive, use.name, dict(use.input))
                results.append({"type": "tool_result", "tool_use_id": use.id, "content": output, "is_error": is_error})
            messages.append({"role": "user", "content": results})
        print("stopped: turn limit")


LOCAL_MODEL = os.environ.get("LOCAL_MODEL") or "gemma4:e4b-it-q4_K_M"
LOCAL_BASE_URL = os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1"


async def ask_local(question: str) -> None:
    async with Client(server()) as client:
        tools = (await client.list_tools()).tools
        wire_tools = [{"type": "function", "function": {"name": t.name, "description": t.description or "",
                                                        "parameters": t.input_schema}} for t in tools]
        destructive = {t.name for t in tools if t.annotations and t.annotations.destructive_hint}
        messages: list[dict[str, Any]] = [{"role": "user", "content": question}]
        print(f"customer: {question}   (local model: {LOCAL_MODEL})")
        for _ in range(8):
            body = json.dumps({"model": LOCAL_MODEL, "messages": messages, "tools": wire_tools}).encode()
            request = urllib.request.Request(f"{LOCAL_BASE_URL}/chat/completions", data=body,
                                             headers={"Content-Type": "application/json"})
            with urllib.request.urlopen(request, timeout=300) as response:
                choice = json.loads(response.read())["choices"][0]
            message, finish = choice["message"], choice.get("finish_reason")
            calls = message.get("tool_calls") or []
            messages.append({"role": "assistant", "content": message.get("content") or "", "tool_calls": calls} if calls
                            else {"role": "assistant", "content": message.get("content") or ""})
            if not calls:
                print(final_line(finish, message.get("content") or ""))
                return
            for call in calls:
                args = json.loads(call["function"]["arguments"] or "{}")
                output, _ = await run_tool(client, destructive, call["function"]["name"], args)
                messages.append({"role": "tool", "tool_call_id": call["id"], "content": output})
        print("stopped: turn limit")


def load_dotenv(path: Path) -> None:
    if path.exists():
        for line in path.read_text().splitlines():
            key, _, value = line.strip().partition("=")
            if value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    load_dotenv(HERE.parents[1] / ".env")
    local = "--local" in sys.argv
    if "--ask" in sys.argv and not local and not os.environ.get("ANTHROPIC_API_KEY"):
        print("✗ --ask needs ANTHROPIC_API_KEY (put it in .env at the repo root), or add --local for Ollama")
        sys.exit(1)
    if "--ask" in sys.argv:
        question = sys.argv[sys.argv.index("--ask") + 1]
        asyncio.run(ask_local(question) if local else ask(question))
    elif "--bench" in sys.argv:
        asyncio.run(bench())
    else:
        try:
            asyncio.run(tour())
        except Exception:
            if not REFUSED:
                raise
            print(f"refused: {REFUSED[-1]}")
            sys.exit(1)
