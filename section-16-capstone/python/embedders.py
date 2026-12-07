from __future__ import annotations

import json
import os
import sys
import time
import urllib.error
import urllib.request

from ontopic import HashedEmbedder, OllamaEmbedder, normalize

EMBEDDERS = ("hashed", "local", "voyage", "openai")
ATTEMPTS = 5


class ApiEmbedder:

    def __init__(self, provider: str) -> None:
        self.provider = provider
        if provider == "voyage":
            self.model = os.environ.get("VOYAGE_MODEL") or "voyage-4"
            self.url = (os.environ.get("VOYAGE_BASE_URL") or "https://ai.mongodb.com/v1") + "/embeddings"
            self.key = os.environ.get("VOYAGE_API_KEY", "")
        else:
            self.model = os.environ.get("OPENAI_EMBED_MODEL") or "text-embedding-3-small"
            self.url = (os.environ.get("OPENAI_BASE_URL") or "https://api.openai.com/v1") + "/embeddings"
            self.key = os.environ.get("OPENAI_API_KEY", "")
        if not self.key:
            raise SystemExit(f"DESK_EMBED={provider} needs {'VOYAGE' if provider == 'voyage' else 'OPENAI'}_API_KEY "
                             "in section-16-capstone/.env")
        self.name = f"{provider}:{self.model}"

    def embed(self, texts: list[str]) -> list[list[float]]:
        return self.post(texts, "document")

    def embed_query(self, texts: list[str]) -> list[list[float]]:
        return self.post(texts, "query")

    def post(self, texts: list[str], kind: str) -> list[list[float]]:
        payload = {"input": texts, "model": self.model} | ({"input_type": kind} if self.provider == "voyage" else {})
        request = urllib.request.Request(self.url, json.dumps(payload).encode("utf-8"),
                                         {"Content-Type": "application/json", "Authorization": f"Bearer {self.key}"})
        for attempt in range(1, ATTEMPTS + 1):
            try:
                with urllib.request.urlopen(request, timeout=300) as response:
                    body = json.load(response)
                return [normalize(d["embedding"]) for d in sorted(body["data"], key=lambda d: d["index"])]
            except urllib.error.HTTPError as e:
                if attempt == ATTEMPTS or not (e.code == 429 or e.code >= 500):
                    raise
                wait = wait_seconds(e.headers.get("Retry-After"), attempt)
                print(f"{self.name}: HTTP {e.code}, waiting {wait:.0f} s (try {attempt} of {ATTEMPTS})", file=sys.stderr)
                time.sleep(wait)
        raise AssertionError("unreachable")


def wait_seconds(retry_after: str | None, attempt: int) -> float:
    try:
        return min(float(retry_after), 60.0)
    except (TypeError, ValueError):
        return min(5.0 * 2 ** (attempt - 1), 60.0)


def make_embedder(kind: str | None = None):
    kind = kind or os.environ.get("DESK_EMBED") or "hashed"
    if kind not in EMBEDDERS:
        raise SystemExit(f"DESK_EMBED must be one of {', '.join(EMBEDDERS)}, not {kind!r}")
    if kind == "local":
        return OllamaEmbedder()
    if kind in ("voyage", "openai"):
        return ApiEmbedder(kind)
    return HashedEmbedder()
