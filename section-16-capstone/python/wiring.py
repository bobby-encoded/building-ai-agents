from __future__ import annotations

import os
from pathlib import Path

from config import read_json
from desk import Desk
from identity import APPROVER_SCOPES, CUSTOMER_SCOPES, IdentityProvider, Verifier
from models import make_models
from store import Store


def public_key(value: str) -> bytes:
    return value.encode() if value.lstrip().startswith("-----BEGIN") else Path(value).read_bytes()


def open_desk(db: str = ":memory:", model: str | None = None, **options) -> tuple[Desk, IdentityProvider | None]:
    public = os.environ.get("DESK_IDP_PUBLIC_KEY")
    if os.environ.get("DESK_REQUIRE_TOKEN") == "1":
        missing = [k for k in ("DESK_IDP_PUBLIC_KEY", "DESK_AUDIT_KEY") if not os.environ.get(k)]
        if missing:
            raise SystemExit(f"{', '.join(missing)} not set. A deployed desk trusts only your identity provider's "
                             "public key and keeps its own audit key (see the Deploy part of the README).")
        if (model or os.environ.get("DESK_MODEL")) not in ("claude", "local"):
            raise SystemExit("DESK_MODEL isn't claude or local. A deployed desk never runs on the scripted test model "
                             "(see the Deploy part of the README).")
    idp = None if public else IdentityProvider()
    verifier = Verifier(public_key(public) if public else idp.public_pem())
    return Desk(Store(db), verifier, make_models(model), **options), idp


def stand_in_login(idp: IdentityProvider, name: str, role: str, now: int) -> str | None:
    if role == "approver":
        if name not in read_json("staff.json")["approvers"]:
            return None
        return idp.issue(name, APPROVER_SCOPES, now + 15 * 60)
    return idp.issue(name, CUSTOMER_SCOPES, now + 15 * 60)
