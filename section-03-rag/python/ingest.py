from __future__ import annotations

import hashlib
import re
from dataclasses import dataclass
from pathlib import Path

MAX_CHUNK_CHARS = 1200
OVERLAP_CHARS = 200

NAVIGATION_HEADINGS = {"see also", "related articles"}

INJECTION = re.compile(r"ignore (all |any )?(previous|prior|above) instructions"
                       r"|disregard (the |your )?(system prompt|instructions)|you are now", re.IGNORECASE)


@dataclass
class Chunk:
    id: str
    file: str
    heading: str
    text: str
    flagged: bool = False
    part: int = 0

    @property
    def source(self) -> str:
        """What an answer cites: file#section, e.g. refunds.md#Damaged items."""
        suffix = f" (part {self.part})" if self.part else ""
        return f"{self.file}#{self.heading.split(' > ')[-1]}{suffix}"

    @property
    def version(self) -> str:
        """A short hash of the chunk's content. Edit the article and the version changes, so a citation that
        carries it says exactly which text the answer came from."""
        return hashlib.sha256(f"{self.heading}\n{self.text}".encode("utf-8")).hexdigest()[:8]

    @property
    def versioned_source(self) -> str:
        """refunds.md#Damaged items@1a2b3c4d: the citation plus the version it was answered from."""
        return f"{self.source}@{self.version}"


def split_by_headings(markdown: str) -> list[tuple[str, str]]:
    title, heading, in_code = "", "", False
    lines: list[str] = []
    sections: list[tuple[str, str]] = []

    def flush() -> None:
        body = "\n".join(lines).strip()
        if body:
            sections.append((heading or title, body))
        lines.clear()

    for line in markdown.splitlines():
        if line.startswith("```"):
            in_code = not in_code
        elif not in_code and line.startswith("# "):
            title = line[2:].strip()
            continue
        elif not in_code and line.startswith("## "):
            flush()
            heading = f"{title} > {line[3:].strip()}"
            continue
        lines.append(line)
    flush()
    return sections


def cap_with_overlap(body: str) -> list[str]:
    if len(body) <= MAX_CHUNK_CHARS:
        return [body]
    pieces: list[str] = []
    current = ""
    for paragraph in (p for p in body.split("\n\n") if p.strip()):
        if current and len(current) + len(paragraph) + 2 > MAX_CHUNK_CHARS:
            pieces.append(current)
            current = current[-OVERLAP_CHARS:] + "\n\n" + paragraph
        else:
            current = paragraph if not current else current + "\n\n" + paragraph
    if current:
        pieces.append(current)
    return pieces


def is_navigation(heading: str) -> bool:
    return heading.split(" > ")[-1].strip().lower() in NAVIGATION_HEADINGS


def chunk_file(path: Path) -> list[Chunk]:
    return chunk_text(path.name, path.read_text(encoding="utf-8"))


def chunk_text(name: str, markdown: str) -> list[Chunk]:
    chunks: list[Chunk] = []
    sections: dict[str, list[Chunk]] = {}
    for heading, body in split_by_headings(markdown):
        if is_navigation(heading):
            continue
        for piece in cap_with_overlap(body):
            chunks.append(Chunk(f"{name}#{len(chunks)}", name, heading, piece,
                                flagged=INJECTION.search(piece) is not None))
            sections.setdefault(chunks[-1].source, []).append(chunks[-1])
    for group in sections.values():
        if len(group) > 1:
            for part, chunk in enumerate(group, 1):
                chunk.part = part
    return chunks


def chunk_corpus(docs_dir: Path) -> list[Chunk]:
    return [chunk for path in sorted(docs_dir.glob("*.md"), key=lambda p: p.name) for chunk in chunk_file(path)]


def text_for_embedding(chunk: Chunk) -> str:
    return f"{chunk.heading}\n{chunk.text}"
