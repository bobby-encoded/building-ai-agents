from __future__ import annotations

READ_ONLY = {"lookup_order", "track_order", "search_help", "load_skill"}


def annotations(tool: str) -> dict:
    if tool in READ_ONLY:
        return {"readOnlyHint": True, "openWorldHint": False}
    return {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": True, "openWorldHint": False}


def call(desk, session: dict, token: str, tool: str, args: dict, now: int) -> tuple[str, bool]:
    claims, problem = desk.verifier.verify(token, now)
    if claims is None or "orders:read" not in claims.scopes:
        return f"Sign in again: {problem or 'not a customer token'}.", True
    if session.get("customer") != claims.subject:
        run_id = desk.store.new_run(claims.subject, "MCP session", now)
        session.update(customer=claims.subject, run_id=run_id,
                       toolbox=desk.toolbox_type(desk.store, desk.library, claims.subject, run_id, desk.agent, now,
                                                 desk.pay))
    toolbox = session["toolbox"]
    text, is_error = toolbox.call(tool, args)
    desk.audit.append(desk.agent_id, claims.subject, session["run_id"],
                      [{"type": "mcp", "tool": tool, "customer": claims.subject}] + toolbox.events, now)
    toolbox.events.clear()
    return text, is_error
