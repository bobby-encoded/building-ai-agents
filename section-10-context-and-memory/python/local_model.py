from __future__ import annotations

import json
import os
import urllib.request

from memory import Turn

MODEL = os.environ.get("LOCAL_MODEL") or "gemma4:e4b-it-q4_K_M"
BASE_URL = os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1"
PROMPT = ("Summarise these earlier turns of a support chat in one short sentence, for the agent to read before "
          "its next reply. Reply with the sentence only.")


def summarise(older: list[Turn]) -> str:
    chat = "\n".join(f"{t.role}: {t.text}" for t in older)
    body = json.dumps({"model": MODEL, "temperature": 0, "max_tokens": 2000,
                       "messages": [{"role": "system", "content": PROMPT}, {"role": "user", "content": chat}]}).encode()
    request = urllib.request.Request(f"{BASE_URL}/chat/completions", body, {"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=300) as response:
        text = json.load(response)["choices"][0]["message"].get("content") or ""
    return " ".join(text.split())


def available() -> str:
    try:
        with urllib.request.urlopen(f"{BASE_URL}/models", timeout=5) as response:
            names = [m["id"] for m in json.load(response).get("data", [])]
    except OSError:
        return f"No model server at {BASE_URL}. Start Ollama (open the app, or run: ollama serve)."
    return "" if MODEL in names else f"{MODEL} isn't pulled yet. Run: ollama pull {MODEL}"
