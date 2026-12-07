import os
import sys
from pathlib import Path

MIN_PYTHON = (3, 12)
DEFAULT_MODEL = "claude-haiku-5-5"


def load_dotenv(path: Path) -> None:
    if not path.exists():
        return
    for line in path.read_text().splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        if value and key not in os.environ:
            os.environ[key] = value


def main() -> int:
    load_dotenv(Path(__file__).resolve().parents[2] / ".env")
    ok = True

    version = sys.version_info[:3]
    if version >= MIN_PYTHON:
        print(f"✓ Python {'.'.join(map(str, version))}")
    else:
        print(f"✗ Python {'.'.join(map(str, version))}: need {MIN_PYTHON[0]}.{MIN_PYTHON[1]} or newer")
        ok = False

    try:
        import anthropic

        print(f"✓ anthropic SDK {anthropic.__version__}")
    except ImportError:
        print("✗ anthropic SDK not installed: run `uv sync` in this folder")
        return 1

    has_key = bool(os.environ.get("ANTHROPIC_API_KEY"))
    print(f"{'✓' if has_key else '•'} ANTHROPIC_API_KEY {'is set' if has_key else 'not set: offline mode'}")

    if "--live" in sys.argv:
        if not has_key:
            print("✗ --live needs ANTHROPIC_API_KEY (put it in .env at the repo root)")
            return 1
        model = os.environ.get("CLAUDE_FAST_MODEL") or DEFAULT_MODEL
        message = anthropic.Anthropic().messages.create(
            model=model,
            max_tokens=2_000,
            output_config={"effort": "low"},
            messages=[{"role": "user", "content": "Reply with exactly: setup works"}],
        )
        if message.stop_reason != "end_turn":
            print(f"✗ the call stopped early (stop_reason: {message.stop_reason}); raise max_tokens and try again")
            return 1
        text = "".join(block.text for block in message.content if block.type == "text")
        print(f"✓ {message.model} replied: {text!r} "
              f"({message.usage.input_tokens} in / {message.usage.output_tokens} out tokens)")

    print("Ready." if ok else "Fix the ✗ lines above.")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    raise SystemExit(main())
