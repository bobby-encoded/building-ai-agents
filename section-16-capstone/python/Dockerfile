FROM ghcr.io/astral-sh/uv:0.13.13-python3.15-trixie-slim
WORKDIR /app/python
COPY python/pyproject.toml python/uv.lock ./
RUN uv sync --frozen --no-dev
COPY data /app/data
COPY python/*.py ./
COPY python/upgrades ./upgrades
COPY python/reference ./reference
RUN useradd --create-home --uid 10001 desk && mkdir -p /app/state && chown desk /app/state
USER desk
ENV DESK_REQUIRE_TOKEN=1 DESK_DB=/app/state/desk.sqlite3
EXPOSE 8000
CMD ["/app/python/.venv/bin/uvicorn", "app:app", "--host", "0.0.0.0", "--port", "8000"]
