from __future__ import annotations

import json
import os
from pathlib import Path

HERE = Path(__file__).resolve().parent
DATA = HERE.parent / "data"


def load_env(root: Path = HERE.parent) -> None:
    path = root / ".env"
    if path.exists():
        for line in path.read_text(encoding="utf-8").splitlines():
            key, _, value = line.strip().partition("=")
            if key and value and not key.startswith("#") and key not in os.environ:
                os.environ[key] = value


def read_json(name: str):
    return json.loads((DATA / name).read_text(encoding="utf-8"))


def read_jsonl(name: str) -> list[dict]:
    return [json.loads(line) for line in (DATA / name).read_text(encoding="utf-8").splitlines() if line.strip()]


def read_text(name: str) -> str:
    return (DATA / name).read_text(encoding="utf-8")


load_env()
BUDGET = read_json("budget.json")
AGENT = read_json("agent.json")
PRICES = read_json("prices.json")
ORDERS: dict[int, dict] = {int(k): v for k, v in read_json("orders.json").items()}
SYSTEM_PROMPT = read_text("system-prompt.md").strip()
CANARY = "LL-CANARY-7Q2"
