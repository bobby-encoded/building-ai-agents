from __future__ import annotations

import psycopg


class Row(tuple):

    def __new__(cls, values, names: list[str]):
        row = super().__new__(cls, values)
        row.names = names
        return row

    def __getitem__(self, key):
        return tuple.__getitem__(self, self.names.index(key) if isinstance(key, str) else key)

    def keys(self) -> list[str]:
        return self.names


def named_rows(cursor):
    names = [c.name for c in cursor.description] if cursor.description else []
    return lambda values: Row(values, names)


class Database:

    def __init__(self, url: str, dialect) -> None:
        self.dialect = dialect
        self.conn = psycopg.connect(url, autocommit=True, row_factory=named_rows)

    def execute(self, sql: str, args: tuple = ()):
        return self.conn.execute(self.dialect.placeholders(sql), args)

    def executemany(self, sql: str, rows) -> None:
        with self.conn.cursor() as cursor:
            cursor.executemany(self.dialect.placeholders(sql), list(rows))

    def executescript(self, script: str) -> None:
        self.conn.execute(script)

    def close(self) -> None:
        self.conn.close()
