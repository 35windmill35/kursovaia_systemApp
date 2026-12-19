"""Поправочные коэффициенты оценок трудоёмкости.

Коэффициент группы = сумма фактических минут / сумма оценок (ТЗ, раздел 4.2.1):
при оценке 60 минут и фактическом времени 75 минут коэффициент 1,25.
При нулевой сумме оценок коэффициент не вычисляется (null).
"""

from __future__ import annotations

import math
from typing import Any

import numpy as np
import pandas as pd

from . import SCHEMA_VERSION

NO_CATEGORY = "Без категории"


class ContractError(ValueError):
    """Запрос не соответствует контракту."""


def _number(value: Any, field: str, index: int, *, allow_none: bool) -> float | None:
    if value is None:
        if allow_none:
            return None
        raise ContractError(f"observations[{index}].{field}: значение обязательно")
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ContractError(f"observations[{index}].{field}: ожидается число")
    number = float(value)
    if not math.isfinite(number) or number < 0:
        raise ContractError(f"observations[{index}].{field}: ожидается неотрицательное число")
    return number


def parse_request(request: Any) -> pd.DataFrame:
    """Проверяет запрос и превращает наблюдения в таблицу pandas."""
    if not isinstance(request, dict):
        raise ContractError("запрос должен быть объектом JSON")
    version = request.get("schema_version")
    if version != SCHEMA_VERSION:
        raise ContractError(f"неподдерживаемая версия схемы: {version!r} (ожидается {SCHEMA_VERSION})")
    observations = request.get("observations")
    if not isinstance(observations, list):
        raise ContractError("поле observations должно быть массивом")

    rows = []
    for i, item in enumerate(observations):
        if not isinstance(item, dict):
            raise ContractError(f"observations[{i}]: ожидается объект")
        category = item.get("category")
        if category is not None and not isinstance(category, str):
            raise ContractError(f"observations[{i}].category: ожидается строка или null")
        rows.append(
            {
                "task_id": str(item.get("task_id", "")),
                "category": category.strip() if isinstance(category, str) and category.strip() else NO_CATEGORY,
                # Задача без оценки — наблюдение с нулевой оценкой: оно учитывается в факте группы.
                "estimate_min": _number(item.get("estimate_min"), "estimate_min", i, allow_none=True) or 0.0,
                "actual_min": _number(item.get("actual_min"), "actual_min", i, allow_none=False),
            }
        )
    return pd.DataFrame(rows, columns=["task_id", "category", "estimate_min", "actual_min"])


def _group_result(category: str, estimates: np.ndarray, actuals: np.ndarray) -> dict[str, Any]:
    estimate_total = float(np.sum(estimates))
    actual_total = float(np.sum(actuals))
    with_estimate = estimates > 0
    ratios = actuals[with_estimate] / estimates[with_estimate]
    return {
        "category": category,
        "observations": int(estimates.size),
        "estimate_total_min": round(estimate_total, 1),
        "actual_total_min": round(actual_total, 1),
        # Главный результат по ТЗ. None — сумма оценок равна нулю, коэффициент не вычисляется.
        "factor": round(actual_total / estimate_total, 3) if estimate_total > 0 else None,
        # Дополнительно: насколько стабильны оценки внутри группы (медиана и разброс отношений факт/оценка).
        "median_ratio": round(float(np.median(ratios)), 3) if ratios.size else None,
        "ratio_std": round(float(np.std(ratios, ddof=1)), 3) if ratios.size > 1 else None,
    }


def compute(request: Any) -> dict[str, Any]:
    """Вычисляет коэффициенты по категориям и в целом. Ошибки контракта — ContractError."""
    frame = parse_request(request)
    groups = []
    if not frame.empty:
        for category, group in frame.groupby("category", sort=True):
            groups.append(
                _group_result(
                    str(category),
                    group["estimate_min"].to_numpy(dtype=float),
                    group["actual_min"].to_numpy(dtype=float),
                )
            )
    overall = _group_result(
        "Все задачи",
        frame["estimate_min"].to_numpy(dtype=float),
        frame["actual_min"].to_numpy(dtype=float),
    )
    return {"schema_version": SCHEMA_VERSION, "groups": groups, "overall": overall}
