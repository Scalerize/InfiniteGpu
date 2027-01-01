"""A single encrypted checkpoint per exchange, with atomic compare-and-swap updates."""
from __future__ import annotations

import hashlib
import json
import sqlite3
from pathlib import Path
from uuid import UUID

from cryptography.fernet import Fernet

from .catalog import encode


class Interrupted(RuntimeError):
    """Review any effects before starting a new exchange."""


class Journal:
    def __init__(self, path: Path, key: bytes, *, account: str, device: str):
        if not account or not device:
            raise ValueError("An account and an initiating device are required")
        self._scope = (account, device)
        self._cipher = Fernet(key)
        self._db = sqlite3.connect(path, timeout=1)
        self._db.execute("CREATE TABLE IF NOT EXISTS progress (id TEXT PRIMARY KEY, rev INTEGER, data BLOB)")

    def _id(self, exchange: UUID) -> str:
        return hashlib.sha256(encode([*self._scope, str(exchange)]).encode()).hexdigest()

    def load(self, exchange: UUID, binding: str) -> dict | None:
        key = self._id(exchange)
        row = self._db.execute("SELECT rev,data FROM progress WHERE id=?", (key,)).fetchone()
        if row is None:
            return None
        snapshot = json.loads(self._cipher.decrypt(row[1]))
        if (snapshot["key"], snapshot["rev"], snapshot["binding"]) != (key, row[0], binding):
            raise Interrupted("The exchange or its authorized tools have changed")
        if snapshot["phase"] in ("running", "stopped"):
            raise Interrupted("Stopped or uncertain action. Review it before starting a new exchange.")
        return snapshot

    def save(self, exchange: UUID, state: dict) -> None:
        key = self._id(exchange)
        rev = state.get("rev", 0)
        data = self._cipher.encrypt(encode({**state, "key": key, "rev": rev + 1}).encode())
        with self._db:
            if rev == 0:
                cursor = self._db.execute("INSERT OR IGNORE INTO progress VALUES (?,1,?)", (key, data))
            else:
                cursor = self._db.execute("UPDATE progress SET rev=rev+1,data=? WHERE id=? AND rev=?",
                                          (data, key, rev))
            if cursor.rowcount != 1:
                raise Interrupted("This exchange is active elsewhere")
        state["rev"] = rev + 1

    def remove(self, exchange: UUID) -> None:
        """After reviewing an exchange, forget its checkpoint. Do not reuse its identifier."""
        with self._db:
            self._db.execute("DELETE FROM progress WHERE id=?", (self._id(exchange),))

    def close(self) -> None:
        self._db.close()
