from __future__ import annotations

import json
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

from llm import FAST_MODEL, Transport

disconnect_log: list[str] = []


def make_handler(transport: Transport) -> type[BaseHTTPRequestHandler]:
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self) -> None:  # noqa: N802
            url = urlparse(self.path)
            if url.path != "/chat":
                self.send_error(404)
                return
            question = parse_qs(url.query).get("q", ["What is SSE?"])[0]

            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("X-Accel-Buffering", "no")
            self.end_headers()

            chunks = 0
            stream = transport.stream(model=FAST_MODEL, system="Answer in two sentences.", user=question)
            try:
                for text in stream:
                    self.wfile.write(f"event: token\ndata: {json.dumps({'text': text})}\n\n".encode())
                    self.wfile.flush()
                    chunks += 1
                done = {"output_tokens": transport.last_usage.output_tokens, "stop_reason": transport.last_stop_reason}
                self.wfile.write(f"event: done\ndata: {json.dumps(done)}\n\n".encode())
            except (BrokenPipeError, ConnectionResetError):
                disconnect_log.append(f"client disconnected after {chunks} chunks; upstream stream closed")
            finally:
                close = getattr(stream, "close", None)
                if close is not None:
                    close()

        def log_message(self, *args: object) -> None:
            return

    return Handler


def start(transport: Transport, port: int = 8790) -> ThreadingHTTPServer:
    server = ThreadingHTTPServer(("127.0.0.1", port), make_handler(transport))
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server
