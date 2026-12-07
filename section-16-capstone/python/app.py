from __future__ import annotations

import hmac
import json
import os
import sys
import time
from pathlib import Path

from fastapi import Depends, FastAPI, Header, HTTPException
from fastapi.responses import JSONResponse
from pydantic import BaseModel

from desk import Run, customer_view, staff_view
from store import run_number
from wiring import open_desk, stand_in_login

TOKEN = os.environ.get("DESK_TOKEN", "")
if os.environ.get("DESK_REQUIRE_TOKEN") == "1" and not TOKEN:
    raise SystemExit("DESK_TOKEN isn't set. A deployed desk must not be open to everyone (see the Deploy part of the README).")

desk, idp = open_desk(os.environ.get("DESK_DB") or str(Path(__file__).resolve().parent / "desk.sqlite3"))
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


class LoginIn(BaseModel):
    name: str
    role: str = "customer"


class TicketIn(BaseModel):
    text: str


class DecisionIn(BaseModel):
    approve: bool


class SettleIn(BaseModel):
    paid: bool


@app.get("/health")
def health() -> dict:
    return {"ok": True}


@app.post("/login", dependencies=[Depends(require_service_token)])
def login(body: LoginIn) -> dict:
    """LOCAL STAND-IN for an identity provider. Never deployed."""
    if idp is None:
        raise HTTPException(404, "no stand-in login: sign in with the identity provider")
    token = stand_in_login(idp, body.name, body.role, int(time.time()))
    if token is None:
        raise HTTPException(403, f"{body.name} isn't on the staff list (data/staff.json)")
    return {"token": token, "stand_in": True}


@app.post("/tickets", dependencies=[Depends(require_service_token)])
def post_ticket(body: TicketIn, x_user_token: str = Header(default="")) -> dict:
    run = desk.ticket(x_user_token, body.text)
    if run.status == "unauthorised":
        raise HTTPException(401, "sign in again")
    return customer_view(run)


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


@app.get("/audit", dependencies=[Depends(require_service_token)])
def get_audit(x_user_token: str = Header(default="")) -> dict:
    staff(x_user_token)
    broken = desk.audit.verify()
    return {"intact": broken == 0, "broken_at": broken or None, "events": desk.audit.events()}
