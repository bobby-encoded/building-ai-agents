from __future__ import annotations

import hmac
import json
import os
import queue
import sys
import threading
import time
from pathlib import Path
from typing import Literal

from fastapi import Depends, FastAPI, Header, HTTPException
from fastapi.responses import FileResponse, JSONResponse, StreamingResponse
from pydantic import BaseModel

import page
import payments
from desk import Run, customer_view, staff_view
from knowledge import build
from store import run_number
from wiring import open_desk, stand_in_login

TOKEN = os.environ.get("DESK_TOKEN", "")
if os.environ.get("DESK_REQUIRE_TOKEN") == "1" and not TOKEN:
    raise SystemExit("DESK_TOKEN isn't set. A deployed desk must not be open to everyone (see guide/deploy.md).")

desk, idp = open_desk(os.environ.get("DESK_DB") or str(Path(__file__).resolve().parent / "desk.sqlite3"))
MAX_TICKET = 2000
app = FastAPI(title="Ladle & Loom support desk")
print(f"support desk · {desk.agent_id} · model: {desk.models.label}"
      + (" · /login: local stand-in" if idp else " · identity provider: public key only"), file=sys.stderr, flush=True)
STATUS = {"decided": 200, "already decided": 409, "settle first": 409, "payment failed": 502, "payment unknown": 502,
          "settled": 200, "can't settle": 409, "not allowed": 403, "no such refund": 404}


def require_service_token(authorization: str = Header(default="")) -> None:
    if TOKEN and not hmac.compare_digest(authorization.encode(), f"Bearer {TOKEN}".encode()):
        raise HTTPException(401, "missing or wrong service token")


def staff(token: str) -> str:
    claims, problem = desk.verifier.verify(token, desk.now())
    if claims is None or "refunds:approve" not in claims.scopes:
        raise HTTPException(403, problem or "needs a staff token")
    return claims.subject


def on_this_machine() -> None:
    if idp is None or TOKEN:
        raise HTTPException(404, "only on a desk that runs on your own machine")


def checked(text: str) -> str:
    if not text.strip():
        raise HTTPException(422, "write a message first")
    if len(text) > MAX_TICKET:
        raise HTTPException(422, f"keep it under {MAX_TICKET:,} characters")
    return text


class LoginIn(BaseModel):
    name: str
    role: str = "customer"


class TicketIn(BaseModel):
    text: str


class DecisionIn(BaseModel):
    approve: bool


class SettleIn(BaseModel):
    paid: bool


class SwitchIn(BaseModel):
    on: bool


class ProviderIn(BaseModel):
    answer: Literal["pays", "declines", "silent"]


@app.get("/", dependencies=[Depends(on_this_machine)], include_in_schema=False)
def show_page() -> FileResponse:
    return FileResponse(page.PAGE, headers={"Cache-Control": "no-store"})


@app.get("/health")
def health() -> dict:
    return {"ok": True}


@app.post("/login", dependencies=[Depends(require_service_token)])
def login(body: LoginIn) -> dict:
    """LOCAL STAND-IN for an identity provider. Never deployed."""
    if idp is None:
        raise HTTPException(404, "no stand-in login: sign in with the identity provider")
    if not body.name.strip():
        raise HTTPException(422, "name is required")
    token = stand_in_login(idp, body.name, body.role, int(time.time()))
    if token is None:
        raise HTTPException(403, f"{body.name} isn't on the staff list (data/staff.json)")
    return {"token": token, "stand_in": True}


@app.post("/tickets", dependencies=[Depends(require_service_token)])
def post_ticket(body: TicketIn, x_user_token: str = Header(default="")) -> dict:
    run = desk.ticket(x_user_token, checked(body.text))
    if run.status == "unauthorised":
        raise HTTPException(401, "sign in again")
    return customer_view(run)


@app.post("/tickets/stream", dependencies=[Depends(require_service_token)])
def post_ticket_stream(body: TicketIn, x_user_token: str = Header(default="")) -> StreamingResponse:
    text = checked(body.text)
    reliability = build("reliability")
    happened: queue.Queue = queue.Queue()

    def work() -> None:
        try:
            happened.put(desk.ticket(x_user_token, text, on_event=happened.put))
        except Exception as e:
            happened.put(e)

    threading.Thread(target=work, daemon=True).start()
    return StreamingResponse(stream(reliability, happened), media_type="text/event-stream")


def stream(reliability, happened: queue.Queue):
    shown: set[str] = set()
    while True:
        item = happened.get()
        if isinstance(item, Exception):
            yield reliability.sse("error", {"message": "Something went wrong. A person will pick this up."})
            return
        if isinstance(item, Run):
            if item.status == "unauthorised":
                yield reliability.sse("error", {"message": "sign in again"})
                return
            view = customer_view(item)
            for sentence in reliability.sentences(view["reply"]):
                yield reliability.sse("reply", {"text": sentence})
            yield reliability.sse("done", view)
            return
        line = reliability.progress(item)
        if line and line not in shown:
            shown.add(line)
            yield reliability.sse("progress", {"text": line})


@app.post("/approvals/{run}", dependencies=[Depends(require_service_token)])
def post_approval(run: str, body: DecisionIn, x_user_token: str = Header(default="")) -> JSONResponse:
    decision = desk.decide(run, x_user_token, body.approve)
    if decision.run is None:
        raise HTTPException(STATUS[decision.outcome], decision.note)
    return JSONResponse(staff_view(decision.run, decision.note), STATUS[decision.outcome])


@app.post("/approvals/{run}/settle", dependencies=[Depends(require_service_token)])
def post_settle(run: str, body: SettleIn, x_user_token: str = Header(default="")) -> JSONResponse:
    decision = desk.settle(run, x_user_token, body.paid)
    if decision.run is None:
        raise HTTPException(STATUS[decision.outcome], decision.note)
    return JSONResponse(staff_view(decision.run, decision.note), STATUS[decision.outcome])


@app.get("/runs/{run}", dependencies=[Depends(require_service_token)])
def get_run(run: str, x_user_token: str = Header(default="")) -> dict:
    row = desk.store.run_row(run_number(run))
    claims, _ = desk.verifier.verify(x_user_token, desk.now())
    if row is None or claims is None or (claims.subject != row["customer"] and "refunds:approve" not in claims.scopes):
        raise HTTPException(404, "no such run")
    saved = Run(row["id"], row["customer"], row["ticket"], row["route"], row["status"], row["reply"],
                json.loads(row["cites"]), row["handoff"])
    return staff_view(saved) if "refunds:approve" in claims.scopes else customer_view(saved)


@app.get("/desk", dependencies=[Depends(require_service_token)])
def get_desk(x_user_token: str = Header(default="")) -> dict:
    staff(x_user_token)
    return page.report(desk)


@app.post("/local/provider", dependencies=[Depends(on_this_machine)])
def set_provider(body: ProviderIn) -> dict:
    payments.PROVIDER.answer = body.answer
    return {"provider": body.answer}


@app.post("/local/pause", dependencies=[Depends(on_this_machine)])
def set_pause(body: SwitchIn) -> dict:
    page.pause(body.on)
    return {"paused": body.on}


@app.post("/local/edit-the-audit-log", dependencies=[Depends(on_this_machine)])
def set_edited(body: SwitchIn) -> dict:
    page.edit_first_record(desk, body.on)
    return {"edited": body.on}


@app.get("/audit", dependencies=[Depends(require_service_token)])
def get_audit(x_user_token: str = Header(default="")) -> dict:
    staff(x_user_token)
    broken = desk.audit.verify()
    return {"intact": broken == 0, "broken_at": broken or None, "events": desk.audit.events()}
