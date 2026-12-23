"""Small, locked, atomic JSON state store for the controller."""

from __future__ import annotations

import fcntl
import json
import os
import tempfile
from contextlib import contextmanager
from pathlib import Path
from typing import Any, Iterator, Mapping


class StateError(Exception):
    """Base class for state store errors."""


class StateLockError(StateError):
    """Another controller invocation already holds the state lock."""


class StateCorruptError(StateError):
    """The state file exists but is not a JSON object."""


class StateStore:
    """A single JSON document guarded by an exclusive flock."""

    def __init__(self, directory: str | Path, filename: str = "state.json") -> None:
        self.directory = Path(directory)
        self.path = self.directory / filename
        self.lock_path = self.directory / f"{filename}.lock"

    def _ensure_directory(self) -> None:
        self.directory.mkdir(parents=True, exist_ok=True, mode=0o700)

    @contextmanager
    def lock(self) -> Iterator[None]:
        self._ensure_directory()
        fd = os.open(self.lock_path, os.O_CREAT | os.O_RDWR, 0o600)
        try:
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError as exc:
                raise StateLockError(f"state lock is held: {self.lock_path}") from exc
            yield
        finally:
            try:
                fcntl.flock(fd, fcntl.LOCK_UN)
            finally:
                os.close(fd)

    def load(self) -> dict[str, Any]:
        if not self.path.exists():
            return {}
        try:
            raw = self.path.read_text(encoding="utf-8")
            data = json.loads(raw)
        except (OSError, json.JSONDecodeError) as exc:
            raise StateCorruptError(f"cannot read state file {self.path}: {exc}") from exc
        if not isinstance(data, dict):
            raise StateCorruptError(f"state file {self.path} must contain a JSON object")
        return data

    def save(self, state: Mapping[str, Any]) -> None:
        if not isinstance(state, Mapping):
            raise StateError("state must be a mapping")
        self._ensure_directory()
        fd, temp_path = tempfile.mkstemp(dir=self.directory, prefix=".state.", suffix=".tmp", text=True)
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as handle:
                json.dump(dict(state), handle, indent=2, sort_keys=True)
                handle.write("\n")
                handle.flush()
                os.fsync(handle.fileno())
            os.chmod(temp_path, 0o600)
            os.replace(temp_path, self.path)
            try:
                dir_fd = os.open(self.directory, os.O_RDONLY)
                try:
                    os.fsync(dir_fd)
                finally:
                    os.close(dir_fd)
            except OSError:
                pass
        finally:
            if os.path.exists(temp_path):
                os.unlink(temp_path)
