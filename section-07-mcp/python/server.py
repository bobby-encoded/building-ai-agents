from __future__ import annotations

import base64
import functools
import hmac
import json
import logging
import os
import sys
import time
from dataclasses import dataclass
from typing import Annotated

from mcp.server.mcpserver import MCPServer
from mcp.server.mcpserver.exceptions import ToolError
from mcp.types import ToolAnnotations
from pydantic import Field

from make_token import AUDIENCE, sign


@dataclass(frozen=True)
class Order:
    item: str
    total: float
    status: str


ORDERS = {
    3141: Order("Ceramic pour-over set", 64.50, "Delivered yesterday. Damaged in transit."),
    2718: Order("Linen throw blanket", 119.00, "In transit, expected Friday."),
}
POLICY = ("Items damaged in transit get a full refund within 30 days of delivery. In-transit orders can't be "
          "refunded until delivered. Card refunds take 5-7 business days. One refund per order.")
REFUNDED: set[int] = set()

mcp = MCPServer("ladle-and-loom-support", version="1.0.0",
                instructions="Ladle & Loom support tools. Look up the order and read the policy before refunding.")


def audit(event: str) -> None:
    print(f"[audit] {event}", file=sys.stderr, flush=True)


def refusals_audited(tool):
    @functools.wraps(tool)
    def wrapper(*args, **kwargs):
        try:
            return tool(*args, **kwargs)
        except ToolError as refusal:
            audit(f"refused {tool.__name__}: {refusal}")
            raise
    return wrapper


logging.getLogger("mcp.server.mcpserver.server").setLevel(logging.WARNING)


def require_order(order_id: int) -> Order:
    order = ORDERS.get(order_id)
    if order is None:
        raise ToolError(f"Order {order_id} not found. Ask the customer to confirm the order number.")
    return order



@mcp.tool(title="Look up an order",
          annotations=ToolAnnotations(read_only_hint=True, idempotent_hint=True, open_world_hint=False))
@refusals_audited
def lookup_order(order_id: Annotated[int, Field(description="The order number, digits only, e.g. 3141.", gt=0)]) -> str:
    """Look up one order by its number. Returns the item, the total paid and the delivery status.
    Use this before answering any question about a specific order."""
    order = require_order(order_id)
    audit(f"lookup_order order_id={order_id}")
    return f"Order {order_id}: {order.item}, total ${order.total:.2f}. Status: {order.status}"


@mcp.tool(title="Read the refund policy",
          annotations=ToolAnnotations(read_only_hint=True, idempotent_hint=True, open_world_hint=False))
def get_refund_policy() -> str:
    """Return the refund policy. Use this before promising or issuing any refund."""
    return POLICY


@mcp.tool(title="Issue a refund",
          annotations=ToolAnnotations(read_only_hint=False, destructive_hint=True, idempotent_hint=False,
                                      open_world_hint=True))
@refusals_audited
def issue_refund(order_id: Annotated[int, Field(description="The order being refunded.", gt=0)],
                 amount: Annotated[float, Field(description="Dollars. Must equal the order total exactly.", gt=0)]) -> str:
    """Refund an order to the original payment method. IRREVERSIBLE: call it only after lookup_order and
    get_refund_policy show the order qualifies. The host should ask a person to approve this call."""
    order = require_order(order_id)
    if "damaged" not in order.status.lower():
        raise ToolError(f"Order {order_id} doesn't qualify: {order.status}")
    if order_id in REFUNDED:
        raise ToolError(f"Order {order_id} was already refunded. Don't retry: one refund per order.")
    if round(amount, 2) != round(order.total, 2):
        raise ToolError(f"Amount {amount:.2f} doesn't match the order total {order.total:.2f}.")
    REFUNDED.add(order_id)
    audit(f"issue_refund order_id={order_id} amount={amount:.2f}")
    return f"Refund of ${amount:.2f} issued for order {order_id}. Reference RF-{order_id}."



@mcp.resource("support://policies/refund", name="refund-policy", title="Refund policy",
              description="The current refund policy, as plain text.", mime_type="text/plain")
def refund_policy() -> str:
    return POLICY



@mcp.prompt(title="Handle a support ticket")
def handle_ticket(ticket: str) -> str:
    """A ready-made instruction for resolving one customer ticket with this server's tools."""
    return ("You are a support agent for Ladle & Loom. Resolve the ticket below.\n"
            "1. Look up the order with lookup_order.\n"
            "2. Read the refund policy with get_refund_policy.\n"
            "3. Only if the policy allows it, call issue_refund with the exact order total.\n"
            "4. Reply to the customer in two sentences.\n\n"
            f"Ticket: {ticket}")



def check_request(authorization: str, body: bytes, key: str, now: int | None = None) -> tuple[int, str, str]:
    if hmac.compare_digest(authorization.encode(), f"Bearer {key}".encode()):
        return 200, "", ""
    payload, _, signature = authorization.removeprefix("Bearer ").partition(".")
    if not payload or not hmac.compare_digest(signature.encode(), sign(payload, key).encode()):
        return 401, "invalid_token", "no token, or not signed by our key"
    claims = json.loads(base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4)))
    if claims.get("aud") != AUDIENCE:
        return 401, "invalid_token", "token was not issued for this server"
    if claims.get("exp", 0) < (time.time() if now is None else now):
        return 401, "invalid_token", "token expired"
    try:
        message = json.loads(body or b"{}")
    except ValueError:
        message = {}
    wants_refund = message.get("method") == "tools/call" and message.get("params", {}).get("name") == "issue_refund"
    if wants_refund and "refunds:write" not in claims.get("scope", "").split():
        return 403, "insufficient_scope", "issue_refund needs the refunds:write scope"
    return 200, "", ""


def require_token(app, key: str):
    async def guarded(scope, receive, send):
        if scope["type"] != "http":
            return await app(scope, receive, send)
        body, more = b"", True
        while more:
            message = await receive()
            body, more = body + message.get("body", b""), message.get("more_body", False)
        headers = dict(scope["headers"])
        status, error, description = check_request(headers.get(b"authorization", b"").decode(), body, key)
        if status != 200:
            reply = f'{{"error": "{error}", "error_description": "{description}"}}'.encode()
            challenge = f'Bearer error="{error}"' + (', scope="refunds:write"' if status == 403 else "")
            await send({"type": "http.response.start", "status": status,
                        "headers": [(b"content-type", b"application/json"), (b"www-authenticate", challenge.encode()),
                                    (b"content-length", str(len(reply)).encode())]})
            await send({"type": "http.response.body", "body": reply})
            return
        replayed = False

        async def replay():
            nonlocal replayed
            if not replayed:
                replayed = True
                return {"type": "http.request", "body": body, "more_body": False}
            return await receive()
        await app(scope, replay, send)
    return guarded


def serve_http() -> None:
    token = os.environ.get("MCP_TOKEN")
    if not token:
        sys.exit("✗ --http needs MCP_TOKEN: a network server without auth lets anyone issue refunds")
    import uvicorn
    uvicorn.run(require_token(mcp.streamable_http_app(), token), host="127.0.0.1",
                port=int(os.environ.get("MCP_PORT") or 8000), log_level="warning")


if __name__ == "__main__":
    if "--http" in sys.argv:
        serve_http()
    else:
        mcp.run()
