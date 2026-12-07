import sys

import building_on  # noqa: F401
import prompt_tickets
import system_prompt
from tools import TOOLS


def main() -> None:
    sys.stdout.reconfigure(encoding="utf-8")
    if "--local" in sys.argv[1:]:
        prompt_tickets.measure()
    else:
        system_prompt.show([t.name for t in TOOLS])


if __name__ == "__main__":
    main()
