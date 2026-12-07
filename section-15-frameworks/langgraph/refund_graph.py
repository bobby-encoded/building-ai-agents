from __future__ import annotations

import argparse
import os
import sys
from pathlib import Path

from langchain_core.messages import AIMessage, HumanMessage, SystemMessage, ToolMessage
from langchain_core.runnables import RunnableConfig
from langgraph.checkpoint.sqlite import SqliteSaver
from langgraph.graph import END, START, MessagesState, StateGraph
from langgraph.prebuilt import ToolNode
from langgraph.types import Command, interrupt

import support_desk
from llm import create_model, provider_name

CHECKPOINT_DB = str(support_desk.STATE / "checkpoints.sqlite3")

SYSTEM = (
    "You are a support agent for Ladle & Loom, an online kitchen and home-textiles shop. Always look up the order and read the refund "
    "policy before deciding. Refunds need human approval; if one is rejected, do not retry: "
    "tell the customer a person will follow up. Write the customer's reply in plain words: never paste "
    "tool output, keys or timestamps into it."
)

model = create_model().bind_tools(support_desk.ALL_TOOLS)



def agent(state: MessagesState) -> dict:
    reply = model.invoke([SystemMessage(SYSTEM), *state["messages"]])
    return {"messages": [reply]}


def approval(state: MessagesState, config: RunnableConfig) -> dict:
    last: AIMessage = state["messages"][-1]
    thread_id = config["configurable"]["thread_id"]
    out: list[ToolMessage] = []

    for call in last.tool_calls:
        if call["name"] != "issue_refund":
            tool = {t.name: t for t in support_desk.SAFE_TOOLS}[call["name"]]
            out.append(ToolMessage(str(tool.invoke(call["args"])), tool_call_id=call["id"], name=call["name"]))
            continue

        print(f"  [approval] node started for {call['args']} (this line prints again on resume)")

        decision = interrupt({
            "action": "issue_refund",
            "args": call["args"],
            "question": "Approve this refund?",
        })

        if decision.get("approve"):
            key = f"{thread_id}:{call['id']}"
            result = support_desk.refund(call["args"]["order_id"], call["args"]["amount"], key)
            if os.environ.get("CRASH_AFTER_REFUND") == "1":
                raise SystemExit("  [crash] process died right after the refund (simulated)")
        else:
            note = decision.get("note", "")
            result = f"Refund rejected by a human reviewer. {note} Do not retry; tell the customer a person will follow up."
        out.append(ToolMessage(result, tool_call_id=call["id"], name="issue_refund"))

    return {"messages": out}



def route_after_agent(state: MessagesState) -> str:
    last = state["messages"][-1]
    if not getattr(last, "tool_calls", None):
        return END
    if any(c["name"] == "issue_refund" for c in last.tool_calls):
        return "approval"
    return "tools"


def build(checkpointer):
    graph = StateGraph(MessagesState)
    graph.add_node("agent", agent)
    graph.add_node("tools", ToolNode(support_desk.SAFE_TOOLS))
    graph.add_node("approval", approval)
    graph.add_edge(START, "agent")
    graph.add_conditional_edges("agent", route_after_agent, ["tools", "approval", END])
    graph.add_edge("tools", "agent")
    graph.add_edge("approval", "agent")
    return graph.compile(checkpointer=checkpointer)



def stream(app, payload, thread_id: str) -> None:
    config = {"configurable": {"thread_id": thread_id}}
    for update in app.stream(payload, config, stream_mode="updates", durability="sync"):
        for node, value in update.items():
            if node == "__interrupt__":
                request = value[0].value
                print(f"  [paused] {request['question']} {request['args']}")
                print(f"  State is saved in {Path(CHECKPOINT_DB).name}. This process can exit now.")
                print(f"  Resume later with: uv run refund_graph.py resume --thread {thread_id} --approve")
                continue
            for msg in (value or {}).get("messages", []):
                show(node, msg)


def show(node: str, msg) -> None:
    if isinstance(msg, AIMessage) and msg.tool_calls:
        for c in msg.tool_calls:
            print(f"  [{node}] wants {c['name']}({c['args']})")
    elif isinstance(msg, ToolMessage):
        print(f"  [{node}] {msg.name} -> {msg.content}")
    else:
        print(f"  [{node}] {msg.text}")


def cmd_start(args) -> None:
    with SqliteSaver.from_conn_string(CHECKPOINT_DB) as saver:
        stream(build(saver), {"messages": [HumanMessage(args.ticket)]}, args.thread)


def cmd_resume(args) -> None:
    decision = {"approve": args.approve, "note": args.note or ""}
    with SqliteSaver.from_conn_string(CHECKPOINT_DB) as saver:
        stream(build(saver), Command(resume=decision), args.thread)


def cmd_retry(args) -> None:
    with SqliteSaver.from_conn_string(CHECKPOINT_DB) as saver:
        stream(build(saver), None, args.thread)


def cmd_history(args) -> None:
    with SqliteSaver.from_conn_string(CHECKPOINT_DB) as saver:
        app = build(saver)
        config = {"configurable": {"thread_id": args.thread}}
        snapshot = app.get_state(config)
        print(f"  next node(s): {snapshot.next or '(finished)'}")
        print("  checkpoints, newest first (each one is a point you can resume or fork from):")
        for state in app.get_state_history(config):
            step = state.metadata.get("step")
            last = state.values.get("messages", [])[-1:] or ["(empty)"]
            text = last[0].text if hasattr(last[0], "text") else last[0]
            label = text or f"tool call {last[0].tool_calls[0]['name']}"
            print(f"    step {step:>2}  next={list(state.next)!s:<14} last: {str(label)[:70]}")


def cmd_demo(_args) -> None:
    import subprocess

    for path in (CHECKPOINT_DB, support_desk.LEDGER_DB):
        if os.path.exists(path):
            os.remove(path)
    ticket = "Order 3141 arrived cracked. I want my money back."
    py = [sys.executable, __file__]

    def run(title: str, extra: list[str], env: dict | None = None) -> None:
        print(f"\n=== {title} ===", flush=True)
        subprocess.run(py + extra, check=False, env={**os.environ, **(env or {})})

    run("1. Start a run: the agent works until it needs approval, then the process exits",
        ["start", "--thread", "t1", ticket])
    run("2. A NEW process resumes the same thread with approval, then crashes after the refund",
        ["resume", "--thread", "t1", "--approve"], {"CRASH_AFTER_REFUND": "1"})
    run("3. Retry after the crash: the approval node re-runs, the idempotency key blocks a 2nd refund",
        ["retry", "--thread", "t1"])
    run("4. A second ticket for the same order, on a new thread (so a new idempotency key)",
        ["start", "--thread", "t2", "Order 3141 is broken, refund please"])
    run("4b. A person approves it too: the one-refund-per-order rule refuses a second payment",
        ["resume", "--thread", "t2", "--approve"])
    run("5. History of thread t1", ["history", "--thread", "t1"])

    rows = support_desk.ledger_rows()
    print(f"\n=== Ledger: {len(rows)} refund(s) ===", flush=True)
    for row in rows:
        print(f"  {row}")


def main() -> None:
    parser = argparse.ArgumentParser(description=f"LangGraph refund agent. Model: {provider_name()}")
    sub = parser.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("start")
    p.add_argument("--thread", required=True)
    p.add_argument("ticket")
    p = sub.add_parser("resume")
    p.add_argument("--thread", required=True)
    group = p.add_mutually_exclusive_group(required=True)
    group.add_argument("--approve", action="store_true")
    group.add_argument("--reject", action="store_true")
    p.add_argument("--note")
    for name in ("retry", "history"):
        sub.add_parser(name).add_argument("--thread", required=True)
    sub.add_parser("demo")
    args = parser.parse_args()
    handlers = {"start": cmd_start, "resume": cmd_resume, "retry": cmd_retry,
                "history": cmd_history, "demo": cmd_demo}
    handlers[args.cmd](args)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
