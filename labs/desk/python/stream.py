import json
import sys

from embed import embedder_name, hashed_embedding
from ingest import Chunk, text_for_embedding
from search import SearchIndex, rerank_by_key_words


def serve():
    cache = {}
    for line in sys.stdin:
        request = json.loads(line)
        shop, version, query = (request[k] for k in ("shop", "version", "query"))
        slow = request["delay"] > request["budget"]
        key = shop, version, query, slow
        cached = key in cache
        if not cached:
            rows = [r for r in request["rows"] if r["shop"] == shop]
            chunks = [Chunk(r["id"], r["id"], "Policy", r["text"]) for r in rows]
            answer = []
            if chunks:
                vectors = [hashed_embedding(text_for_embedding(c)) for c in chunks]
                index = SearchIndex(chunks, vectors, embedder_name(False, False))
                hits = index.hybrid_search(query, 8)
                if not slow:
                    hits = rerank_by_key_words(query, index, hits)
                answer = [chunks[i].id for i, _ in hits]
            cache[key] = answer
        print(json.dumps(dict(ids=cache[key], cached=cached, fallback=slow)), flush=True)
