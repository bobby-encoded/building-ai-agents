from __future__ import annotations

import logging
import os
import sys
from pathlib import Path
from typing import Annotated

from mcp.server.mcpserver import MCPServer
from mcp.server.mcpserver.exceptions import ToolError
from mcp.types import ToolAnnotations
from pydantic import Field

from desk import Desk
from knowledge import build
from tools import SPECS

ABOUT = {s.name: s for s in SPECS}
logging.getLogger("mcp.server.mcpserver").setLevel(logging.CRITICAL)
ORDER = Annotated[int, Field(description="The 4-digit order number.", gt=0)]


def make_server(desk: Desk, token) -> MCPServer:
    mcp = build("mcp_tools")
    server = MCPServer("ladle-and-loom-desk", version="1.0.0",
                       instructions="Ladle & Loom's support desk tools, for one signed-in customer. A refund always "
                                    "waits for a person to approve it.")

    session: dict = {}

    def run(tool: str, args: dict) -> str:
        text, is_error = mcp.call(desk, session, token(), tool, args, desk.now())
        if is_error:
            raise ToolError(text)
        return text

    def tool(name: str):
        return server.tool(name=name, description=ABOUT[name].description,
                           annotations=ToolAnnotations(**mcp.annotations(name)))

    @tool("lookup_order")
    def lookup_order(order_id: ORDER) -> str:
        return run("lookup_order", {"order_id": order_id})

    @tool("track_order")
    def track_order(order_id: ORDER) -> str:
        return run("track_order", {"order_id": order_id})

    @tool("request_refund")
    def request_refund(order_id: ORDER) -> str:
        return run("request_refund", {"order_id": order_id})

    @tool("search_help")
    def search_help(query: Annotated[str, Field(description=ABOUT["search_help"].about)]) -> str:
        return run("search_help", {"query": query})

    @tool("load_skill")
    def load_skill(name: Annotated[str, Field(description=ABOUT["load_skill"].about)]) -> str:
        return run("load_skill", {"name": name})

    return server


if __name__ == "__main__":
    from wiring import open_desk
    user = os.environ.get("DESK_USER_TOKEN", "")
    if not user:
        raise SystemExit("DESK_USER_TOKEN isn't set: the MCP server acts for one signed-in customer "
                         "(uv run identity.py token ... gives one).")
    desk, _ = open_desk(os.environ.get("DESK_DB") or str(Path(__file__).resolve().parent / "desk.sqlite3"))
    print(f"MCP server · {desk.agent_id} · tools for one customer, through the desk's tool layer", file=sys.stderr)
    make_server(desk, lambda: user).run()
