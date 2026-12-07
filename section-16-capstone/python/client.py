from __future__ import annotations

import json
import os
import sys
import urllib.error
import urllib.request

URL = os.environ.get("DESK_URL") or "http://127.0.0.1:8000"


def call(method: str, path: str, body: dict | None = None, user: str = "") -> dict:
    headers = {"Content-Type": "application/json"}
    if os.environ.get("DESK_TOKEN"):
        headers["Authorization"] = f"Bearer {os.environ['DESK_TOKEN']}"
    if user:
        headers["X-User-Token"] = user
    data = json.dumps(body).encode() if body is not None else None
    try:
        with urllib.request.urlopen(urllib.request.Request(URL + path, data, headers, method=method), timeout=120) as r:
            return json.load(r)
    except urllib.error.HTTPError as e:
        body = json.load(e)
        return {"error": e.code, "detail": body.get("detail") or body.get("note")}


def main() -> None:
    maya = call("POST", "/login", {"name": "maya"})["token"]
    sam = call("POST", "/login", {"name": "sam", "role": "approver"})["token"]
    run = call("POST", "/tickets", {"text": "Order 3141 arrived cracked. I'd like a refund."}, maya)
    name = run["run"]
    print(f"ticket    {name}  {run['status']}  {run['reply']}")
    print(f"approve   as maya: {call('POST', '/approvals/' + name, {'approve': True}, maya)}")
    if run["status"] != "waiting_approval":
        print("          nothing waits for approval: order 3141 was refunded on an earlier run (delete desk.sqlite3)")
        return
    done = call("POST", "/approvals/" + name, {"approve": True}, sam)
    print(f"approve   as sam:  {done.get('status')}  {done.get('reply')}")
    again = call("POST", "/approvals/" + name, {"approve": True}, sam)
    print(f"again     as sam:  {again.get('error')}  {again.get('detail')}")
    print(f"run       {call('GET', '/runs/' + name, user=maya)}")
    audit = call("GET", "/audit", user=sam)
    print(f"audit     intact={audit['intact']}  events={len(audit['events'])}  "
          f"approvals by: {sorted({e['approver'] for e in audit['events'] if e.get('decision') == 'paid'})}")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
