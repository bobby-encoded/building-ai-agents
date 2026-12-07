import asyncio
import contextlib
import io
import os
import socket
import subprocess
import sys
import time
import urllib.error
import urllib.request

import client
from make_token import make_token

CSHARP_SERVER = client.HERE.parent / "csharp" / "server"

EXPECTED = [
    "CONNECTED  ladle-and-loom-support 1.0.0, MCP protocol 2026-07-28",
    "issue_refund(order_id, amount)  readOnly=False, destructive=True",
    "Order 2718 doesn't qualify: In transit, expected Friday.",
    "Amount 10.00 doesn't match the order total 64.50.",
    '[ok] Refund of $64.50 issued for order 3141. Reference RF-3141.',
    "Order 3141 was already refunded. Don't retry: one refund per order.",
    "Order 9999 not found.",
    "support://policies/refund  text/plain",
    "handle_ticket(ticket)",
]


def ensure_csharp_server_built() -> None:
    if not (CSHARP_SERVER / "bin" / "Debug" / "net11.0" / "ShopServer.dll").exists():
        print("(building the C# server once: dotnet build csharp/server)")
        subprocess.run(["dotnet", "build", "--nologo", "-v", "q", str(CSHARP_SERVER)], check=True, stdout=subprocess.DEVNULL)


@contextlib.contextmanager
def quiet_stderr():  # type: ignore[no-untyped-def]
    """The servers audit every call to stderr, refusals too ("[audit] refused issue_refund: ..."). Those lines are the rules
    working, not test failures, so the tests send that stream to nowhere. The asserts still check every refusal."""
    sys.stderr.flush()
    saved = os.dup(2)
    with open(os.devnull, "w") as devnull:
        os.dup2(devnull.fileno(), 2)
        try:
            yield
        finally:
            os.dup2(saved, 2)
            os.close(saved)


def tour_output(server: str) -> str:
    sys.argv = ["client.py"] + (["--server", server] if server != "python" else [])
    out = io.StringIO()
    with contextlib.redirect_stdout(out), quiet_stderr():
        asyncio.run(client.tour())
    return out.getvalue()


def check(server: str) -> None:
    text = tour_output(server)
    for line in EXPECTED:
        assert line in text, f"{server} server: missing {line!r}"
    assert text.count("[ok]") == 2, text


def test_python_server_enforces_every_rule() -> None:
    check("python")


def test_csharp_server_enforces_every_rule() -> None:
    ensure_csharp_server_built()
    check("csharp")


def free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def post(url: str, token: str | None, tool: str = "lookup_order") -> tuple[int, str]:
    body = ('{"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": "%s", "arguments": {}}}' % tool).encode()
    headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
    if token is not None:
        headers["Authorization"] = f"Bearer {token}"
    try:
        with urllib.request.urlopen(urllib.request.Request(url, data=body, headers=headers, method="POST"), timeout=5) as r:
            return r.status, r.read().decode()
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode()


def test_token_format_is_the_same_in_both_languages() -> None:
    assert make_token("test-token", "orders:read", now=1765000000) == (
        "eyJhdWQiOiJsYWRsZS1hbmQtbG9vbS1tY3AiLCJzY29wZSI6Im9yZGVyczpyZWFkIiwiZXhwIjoxNzY1MDAwOTAwfQ"
        ".ppWB4rvoxmCPHBti2Q-JTgyH9mMAZXt948rViYpAVqk")


def check_tokens(name: str, url: str) -> None:
    key = "test-token"
    status, body = post(url, None)
    assert status == 401, f"{name}: answered without a token ({status})"
    assert post(url, key)[0] not in (401, 403), f"{name}: refused the shared token"
    status, body = post(url, make_token(key, "orders:read", aud="billing-api"))
    assert (status, "not issued for this server" in body) == (401, True), f"{name}: wrong audience got {status} {body}"
    status, body = post(url, make_token(key, "orders:read refunds:write", minutes=-1))
    assert (status, "token expired" in body) == (401, True), f"{name}: expired token got {status} {body}"
    status, body = post(url, make_token("someone-elses-key", "orders:read refunds:write"))
    assert status == 401, f"{name}: a token signed with another key got {status}"
    read_only = make_token(key, "orders:read")
    assert post(url, read_only)[0] not in (401, 403), f"{name}: a read-only token can't look up"
    status, body = post(url, read_only, "issue_refund")
    assert (status, "insufficient_scope" in body) == (403, True), f"{name}: read-only token refunded? {status} {body}"
    os.environ.update(MCP_URL=url, MCP_TOKEN=read_only)
    text = tour_output("http")
    assert text.count("[refused] HTTP 403 insufficient_scope: issue_refund needs the refunds:write scope") == 4, text
    assert "[ok] Order 3141" in text, text


def test_http_servers_check_every_token() -> None:
    ensure_csharp_server_built()
    for name, command in [("csharp", ["dotnet", "run", "--no-build", "--project", str(CSHARP_SERVER), "--", "--http"]),
                          ("python", [sys.executable, str(client.HERE / "server.py"), "--http"])]:
        port = free_port()
        env = {**os.environ, "MCP_TOKEN": "test-token", "MCP_PORT": str(port)}
        proc = subprocess.Popen(command, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            url = f"http://127.0.0.1:{port}/mcp"
            for _ in range(100):
                with socket.socket() as s:
                    if s.connect_ex(("127.0.0.1", port)) == 0:
                        break
                time.sleep(0.1)
            check_tokens(name, url)
            os.environ.update(MCP_URL=url, MCP_TOKEN=make_token("test-token", "orders:read refunds:write"))
            check("http")
        finally:
            proc.terminate()
            proc.wait()


def test_only_a_finished_reply_is_the_answer() -> None:
    assert client.final_line("end_turn", "Refunded.") == "agent: Refunded."
    assert client.final_line("max_tokens", "Refun") == "stopped: the reply hit max_tokens and was cut off"
    assert client.final_line("length", "Refun") == "stopped: the reply hit the length limit and was cut off"


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"✓ {test.__name__}")
    print(f"{len(tests)} passed")
