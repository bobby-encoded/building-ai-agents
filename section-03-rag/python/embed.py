from __future__ import annotations

import json
import math
import os
import re
import urllib.request

HASH_DIM = 512

STOPWORDS = {
    "a", "an", "and", "any", "are", "as", "at", "be", "by", "can", "do", "does", "for", "from", "get", "has",
    "have", "how", "i", "if", "in", "is", "it", "its", "long", "many", "me", "much", "my", "of", "on", "or",
    "our", "so", "take", "that", "the", "there", "this", "to", "we", "what", "when", "where", "which", "who",
    "why", "will", "with", "you", "your",
}


def tokenize(text: str) -> list[str]:
    return [t for t in re.findall(r"[a-z0-9]+", text.lower()) if len(t) > 1 and t not in STOPWORDS]


def fnv1a(text: str) -> int:
    h = 0x811C9DC5
    for byte in text.encode("utf-8"):
        h ^= byte
        h = (h * 0x01000193) & 0xFFFFFFFF
    return h


def hashed_embedding(text: str) -> list[float]:
    vector = [0.0] * HASH_DIM
    for word in tokenize(text):
        padded = f"#{word}#"
        features = [f"w:{word}"] + [f"c:{padded[i:i + 3]}" for i in range(len(padded) - 2)]
        for feature in features:
            h = fnv1a(feature)
            vector[h % HASH_DIM] += 1.0 if (h >> 31) & 1 == 0 else -1.0
    vector = [math.copysign(math.log(1.0 + abs(v)), v) for v in vector]
    return normalize(vector)


def normalize(vector: list[float]) -> list[float]:
    total = 0.0
    for v in vector:
        total += v * v
    norm = math.sqrt(total) or 1.0
    return [v / norm for v in vector]


def embedder_name(live: bool, local: bool = False) -> str:
    if local and os.environ.get("LOCAL_EMBED_MODEL"):
        return "ollama:" + os.environ["LOCAL_EMBED_MODEL"]
    if live and os.environ.get("VOYAGE_API_KEY"):
        return "voyage:" + (os.environ.get("VOYAGE_MODEL") or "voyage-4")
    if live and os.environ.get("OPENAI_API_KEY"):
        return "openai:" + (os.environ.get("OPENAI_EMBED_MODEL") or "text-embedding-3-small")
    return f"hashed-trigram-{HASH_DIM}"


def embed(texts: list[str], kind: str, embedder: str) -> list[list[float]]:
    if embedder.startswith("hashed"):
        return [hashed_embedding(t) for t in texts]
    provider, model = embedder.split(":", 1)
    vectors: list[list[float]] = []
    for start in range(0, len(texts), 64):
        batch = texts[start:start + 64]
        if provider == "ollama":
            url = (os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1") + "/embeddings"
            body = post_json(url, "ollama", {"input": batch, "model": model})
        elif provider == "voyage":
            url = (os.environ.get("VOYAGE_BASE_URL") or "https://ai.mongodb.com/v1") + "/embeddings"
            body = post_json(url, os.environ["VOYAGE_API_KEY"], {"input": batch, "model": model, "input_type": kind})
        else:
            url = (os.environ.get("OPENAI_BASE_URL") or "https://api.openai.com/v1") + "/embeddings"
            body = post_json(url, os.environ["OPENAI_API_KEY"], {"input": batch, "model": model})
        vectors.extend(normalize(d["embedding"]) for d in sorted(body["data"], key=lambda d: d["index"]))
    return vectors


def post_json(url: str, key: str, payload: dict) -> dict:
    request = urllib.request.Request(url, data=json.dumps(payload).encode("utf-8"),
                                     headers={"Content-Type": "application/json", "Authorization": f"Bearer {key}"})
    with urllib.request.urlopen(request, timeout=300) as response:
        return json.loads(response.read())
