"""Точка входа: ``python -m taskplanner_analytics``.

stdin  — запрос JSON (UTF-8);
stdout — ответ JSON (UTF-8);
код возврата: 0 — успех, 2 — запрос не соответствует контракту, 1 — внутренняя ошибка.
При ошибке в stdout пишется {"schema_version": 1, "error": "<текст>"}.
"""

from __future__ import annotations

import json
import sys

from . import SCHEMA_VERSION
from .factors import ContractError, compute


def _write(payload: dict) -> None:
    sys.stdout.buffer.write(json.dumps(payload, ensure_ascii=False).encode("utf-8"))
    sys.stdout.buffer.write(b"\n")
    sys.stdout.flush()


def main() -> int:
    try:
        raw = sys.stdin.buffer.read().decode("utf-8-sig")
        request = json.loads(raw)
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        _write({"schema_version": SCHEMA_VERSION, "error": f"некорректный JSON: {exc}"})
        return 2

    try:
        result = compute(request)
    except ContractError as exc:
        _write({"schema_version": SCHEMA_VERSION, "error": str(exc)})
        return 2
    except Exception as exc:  # noqa: BLE001 — любая ошибка расчёта должна дойти до приложения текстом
        _write({"schema_version": SCHEMA_VERSION, "error": f"ошибка расчёта: {exc}"})
        return 1

    _write(result)
    return 0


if __name__ == "__main__":
    sys.exit(main())
