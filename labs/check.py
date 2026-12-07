import difflib
import os
import subprocess
import sys
from pathlib import Path

LABS = Path(__file__).resolve().parent


def run(command: list[str], folder: Path) -> str:
    env = {**os.environ, "ANTHROPIC_API_KEY": ""}
    done = subprocess.run(command, cwd=folder, env=env, capture_output=True, text=True, encoding="utf-8")
    if done.returncode != 0:
        sys.exit(f"✗ {' '.join(command)} in {folder} failed:\n{done.stdout}{done.stderr}")
    return done.stdout


def main(name: str) -> int:
    lab = LABS / name
    python = run(["uv", "run", "--quiet", "lab.py"], lab / "python")
    csharp = run(["dotnet", "run"], lab / "csharp")
    if python == csharp:
        print(f"✓ {name}: Python and C# print the same {len(python.splitlines())} lines offline")
        return 0
    print(f"✗ {name}: Python and C# differ offline")
    print("".join(difflib.unified_diff(python.splitlines(True), csharp.splitlines(True), "python", "csharp")))
    return 1


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main(sys.argv[1] if len(sys.argv) > 1 else "_template"))
