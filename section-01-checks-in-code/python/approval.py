from __future__ import annotations

import json
import os
import sys
from typing import Callable, Mapping


def approve(name: str, args: dict, env: Mapping[str, str] | None = None, interactive: bool | None = None,
            ask: Callable[[str], str] = input, say: Callable[[str], None] = print) -> bool:
    env = os.environ if env is None else env
    interactive = sys.stdin.isatty() if interactive is None else interactive
    shown = f"{name} {json.dumps(args, separators=(',', ':'))}"
    if env.get("AUTO_APPROVE") == "1":
        say(f"  ✓ approved  {shown} (AUTO_APPROVE=1)")
        return True
    if not interactive:
        say(f"  ✗ refused   {shown} (no one at a terminal to approve it)")
        return False
    return ask(f"  Approve {shown}? [y/N] ").strip().lower() == "y"
