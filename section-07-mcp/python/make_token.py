from __future__ import annotations

import base64
import hashlib
import hmac
import json
import os
import sys
import time

AUDIENCE = "ladle-and-loom-mcp"


def b64(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def sign(payload: str, key: str) -> str:
    return b64(hmac.new(key.encode(), payload.encode(), hashlib.sha256).digest())


def make_token(key: str, scope: str, aud: str = AUDIENCE, minutes: int = 15, now: int | None = None) -> str:
    exp = int(time.time() if now is None else now) + minutes * 60
    payload = b64(json.dumps({"aud": aud, "scope": scope, "exp": exp}, separators=(",", ":")).encode())
    return f"{payload}.{sign(payload, key)}"


if __name__ == "__main__":
    key = os.environ.get("MCP_TOKEN") or sys.exit("✗ set MCP_TOKEN: it's the key the server checks signatures with")
    arg = lambda name, default: sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default  # noqa: E731
    print(make_token(key, arg("--scope", "orders:read"), arg("--aud", AUDIENCE), int(arg("--minutes", "15"))))
