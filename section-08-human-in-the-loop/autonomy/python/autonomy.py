from __future__ import annotations

import sys
from collections.abc import Callable
from pathlib import Path

sys.path.append(str(Path(__file__).resolve().parents[3] / "section-01-checks-in-code" / "python"))

from loop import run                      # noqa: E402
from models import ScriptedModel          # noqa: E402
from tools import AUDIT_LOG, TOOLS        # noqa: E402

AGENTS = {"refund-desk": {"level": "approve", "limit": 50.00}}
TICKET = "Order 3141 arrived cracked, refund please"


def autonomy_guard(level: str, limit: float, person: Callable[[str, dict], bool],
                   drafts: list[str]) -> Callable[[str, dict], bool]:
    def approve(tool: str, args: dict) -> bool:
        if level == "suggest":
            drafts.append(f"{tool} order={args['order_id']} amount={args['amount']:.2f}")
            return False
        if level == "act" and args["amount"] <= limit:
            return True
        return person(tool, args)
    return approve


def ticket(level: str, limit: float) -> tuple[str, str, str]:
    AUDIT_LOG.clear()
    asked, drafts = [], []

    def person(tool: str, args: dict) -> bool:
        asked.append(tool)
        return True

    reply = run(ScriptedModel(), TICKET, TOOLS, autonomy_guard(level, limit, person, drafts), log=lambda _: None)
    who = "drafted for a person" if drafts else ("a person said yes" if asked else "the agent, on its own")
    money = AUDIT_LOG[0] if AUDIT_LOG else "no refund"
    return who, money, reply


def main() -> None:
    sys.stdout.reconfigure(encoding="utf-8")
    print(f"Autonomy levels, one ticket: {TICKET!r} (order total $64.50)\n")
    print(f"  {'level':<9}{'limit':<9}{'who decided':<24}money")
    for level, limit in (("suggest", 0.0), ("approve", 0.0), ("act", 100.0), ("act", 50.0)):
        who, money, _ = ticket(level, limit)
        print(f"  {level:<9}{f'${limit:.0f}' if level == 'act' else '':<9}{who:<24}{money}")
    level = AGENTS["refund-desk"]
    print(f"\n  refund-desk is set to {level['level']} in the list of agents: change the setting, not the prompt.")


if __name__ == "__main__":
    main()
