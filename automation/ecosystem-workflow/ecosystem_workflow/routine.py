"""Triggering on-demand routines and reading their run records."""

from __future__ import annotations

import json
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable, Mapping

from .config import WorkflowConfig


class RoutineError(Exception):
    """The routine manager refused a trigger or a run did not finish."""


@dataclass(frozen=True)
class TriggerReply:
    run_id: str
    duplicate: bool
    raw: dict[str, Any]


@dataclass(frozen=True)
class RunSnapshot:
    run_id: str
    state: str
    tape: dict[str, str]
    messages: tuple[str, ...]
    raw: dict[str, Any]

    def tape_value(self, key: str) -> str:
        if key in self.tape:
            return self.tape[key]
        lowered = key.lower()
        for name, value in self.tape.items():
            if name.lower() == lowered:
                return value
        return ""


def _read_key(path: str | Path) -> str:
    try:
        key = Path(path).read_text(encoding="utf-8").strip()
    except OSError as exc:
        raise RoutineError(f"cannot read routine trigger key {path}: {exc}") from exc
    if not key:
        raise RoutineError(f"routine trigger key file is empty: {path}")
    return key


def trigger_routine(
    config: WorkflowConfig,
    routine_id: str,
    payload: Mapping[str, str],
    dedupe: str,
    timeout: int = 30,
) -> TriggerReply:
    body = json.dumps({"payload": dict(payload), "dedupe": dedupe}).encode("utf-8")
    url = config.trigger_url.rstrip("/") + "/trigger/" + urllib.parse.quote(routine_id, safe="")
    request = urllib.request.Request(url, data=body, method="POST")
    request.add_header("Content-Type", "application/json")
    request.add_header("X-Routine-Key", _read_key(config.trigger_key_file))
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = json.loads(response.read().decode("utf-8"))
    except urllib.error.HTTPError as exc:
        detail = exc.read().decode("utf-8", errors="replace")[:500]
        raise RoutineError(f"trigger {routine_id} refused: HTTP {exc.code} {detail}") from exc
    except (urllib.error.URLError, TimeoutError, OSError, json.JSONDecodeError) as exc:
        raise RoutineError(f"trigger {routine_id} failed: {exc}") from exc

    if not isinstance(raw, dict) or not raw.get("success"):
        raise RoutineError(f"trigger {routine_id} failed: {raw!r}")
    run_id = str(raw.get("runid") or "")
    if not run_id:
        raise RoutineError(f"trigger {routine_id} returned no runid")
    return TriggerReply(run_id=run_id, duplicate=bool(raw.get("duplicate")), raw=raw)


def _ci_get(mapping: Mapping[str, Any], key: str) -> Any:
    if key in mapping:
        return mapping[key]
    lowered = key.lower()
    for name, value in mapping.items():
        if str(name).lower() == lowered:
            return value
    return None


def _parse_tape(raw: Mapping[str, Any]) -> dict[str, str]:
    tape = _ci_get(raw, "tape")
    if not isinstance(tape, Mapping):
        return {}
    pairs = _ci_get(tape, "pairs")
    result: dict[str, str] = {}
    if isinstance(pairs, list):
        for pair in pairs:
            if not isinstance(pair, Mapping):
                continue
            key = _ci_get(pair, "key")
            value = _ci_get(pair, "value")
            if key is not None:
                result[str(key)] = "" if value is None else str(value)
    return result


def _snapshot(run_id: str, raw: Mapping[str, Any]) -> RunSnapshot:
    messages = _ci_get(raw, "messages")
    return RunSnapshot(
        run_id=run_id,
        state=str(_ci_get(raw, "state") or "").lower(),
        tape=_parse_tape(raw),
        messages=tuple(str(item) for item in messages) if isinstance(messages, list) else (),
        raw=dict(raw),
    )


def extract_tape_value(snapshot: RunSnapshot, key: str) -> str:
    return snapshot.tape_value(key)


def wait_for_run(
    config: WorkflowConfig,
    run_id: str,
    sleep_fn: Callable[[float], None] = time.sleep,
    monotonic: Callable[[], float] = time.monotonic,
    poll_seconds: float = 2.0,
) -> RunSnapshot:
    path = Path(config.runs_dir) / f"{run_id}.json"
    deadline = monotonic() + config.run_wait_seconds
    last_state = "missing"
    while True:
        if path.exists():
            try:
                raw = json.loads(path.read_text(encoding="utf-8"))
            except (OSError, json.JSONDecodeError):
                raw = None
            if isinstance(raw, dict):
                snapshot = _snapshot(run_id, raw)
                last_state = snapshot.state or last_state
                if snapshot.state in ("done", "failed", "cancelled"):
                    return snapshot
        if monotonic() >= deadline:
            raise RoutineError(
                f"run {run_id} did not finish within {config.run_wait_seconds}s (last state {last_state})"
            )
        sleep_fn(poll_seconds)
