from __future__ import annotations

import json
import math
import os
import re
import urllib.request
from dataclasses import dataclass
from pathlib import Path

LOCAL_BASE_URL = os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1"
LOCAL_EMBED_MODEL = os.environ.get("LOCAL_EMBED_MODEL") or "embeddinggemma"



HASH_DIM = 512
STOPWORDS = {
    "a", "an", "and", "any", "are", "as", "at", "be", "by", "can", "do", "does", "for", "from", "get", "has",
    "have", "how", "i", "if", "in", "is", "it", "its", "long", "many", "me", "much", "my", "of", "on", "or",
    "our", "so", "take", "that", "the", "there", "this", "to", "we", "what", "when", "where", "which", "who",
    "why", "will", "with", "you", "your",
}


def fnv1a(text: str) -> int:
    h = 0x811C9DC5
    for byte in text.encode("utf-8"):
        h ^= byte
        h = (h * 0x01000193) & 0xFFFFFFFF
    return h


def normalize(vector: list[float]) -> list[float]:
    total = 0.0
    for v in vector:
        total += v * v
    norm = math.sqrt(total) or 1.0
    return [v / norm for v in vector]


def hashed_embedding(text: str) -> list[float]:
    vector = [0.0] * HASH_DIM
    for word in (t for t in re.findall(r"[a-z0-9]+", text.lower()) if len(t) > 1 and t not in STOPWORDS):
        padded = f"#{word}#"
        for feature in [f"w:{word}"] + [f"c:{padded[i:i + 3]}" for i in range(len(padded) - 2)]:
            h = fnv1a(feature)
            vector[h % HASH_DIM] += 1.0 if (h >> 31) & 1 == 0 else -1.0
    return normalize([math.copysign(math.log(1.0 + abs(v)), v) for v in vector])


class HashedEmbedder:
    name = f"hashed-trigram-{HASH_DIM}"

    def embed(self, texts: list[str]) -> list[list[float]]:
        return [hashed_embedding(t) for t in texts]


class OllamaEmbedder:

    def __init__(self, model: str = LOCAL_EMBED_MODEL, base_url: str = LOCAL_BASE_URL) -> None:
        self.name, self.base_url = model, base_url

    def embed(self, texts: list[str]) -> list[list[float]]:
        request = urllib.request.Request(f"{self.base_url}/embeddings",
                                         json.dumps({"model": self.name, "input": texts}).encode("utf-8"),
                                         {"Content-Type": "application/json"})
        with urllib.request.urlopen(request, timeout=300) as response:
            body = json.load(response)
        return [normalize(d["embedding"]) for d in sorted(body["data"], key=lambda d: d["index"])]



@dataclass(frozen=True)
class OnTopicVerdict:
    on_topic: bool
    on: float
    off: float
    nearest: str
    reason: str


def dot(a: list[float], b: list[float]) -> float:
    total = 0.0
    for x, y in zip(a, b):
        total += x * y
    return total


class OnTopic:
    def __init__(self, embedder, on_topic: list[str], off_topic: list[str], margin: float) -> None:
        self.embedder, self.margin = embedder, margin
        self.on_examples, self.off_examples = on_topic, off_topic
        vectors = embedder.embed(on_topic + off_topic)
        self.on_vectors, self.off_vectors = vectors[:len(on_topic)], vectors[len(on_topic):]
        self._seen: dict[str, list[float]] = {}

    @classmethod
    def from_file(cls, path: str | Path, embedder, margin: float | None = None) -> OnTopic:
        """Examples and per-embedder margins from a JSON file shaped like ontopic.json."""
        data = json.loads(Path(path).read_text(encoding="utf-8"))
        margins = data["margins"]
        chosen = margin if margin is not None else margins.get(embedder.name, margins["other"])
        return cls(embedder, data["on_topic"], data["off_topic"], chosen)

    def vector(self, text: str) -> list[float]:
        if text not in self._seen:
            self._seen[text] = self.embedder.embed([text])[0]
        return self._seen[text]

    def check(self, text: str, margin: float | None = None) -> OnTopicVerdict:
        margin = self.margin if margin is None else margin
        query = self.vector(text)
        on = max(dot(query, v) for v in self.on_vectors)
        off_scores = [dot(query, v) for v in self.off_vectors]
        off = max(off_scores)
        if off - on > margin:
            nearest = self.off_examples[off_scores.index(off)]
            return OnTopicVerdict(False, on, off, nearest,
                                  f"nearer \"{nearest}\" ({off:.2f}) than any shop question ({on:.2f})")
        return OnTopicVerdict(True, on, off, "", "ok")
