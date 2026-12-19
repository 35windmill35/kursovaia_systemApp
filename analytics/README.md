# Модуль аналитики (ФТ-9)

Python 3.12+, pandas, NumPy. Вызывается приложением отдельным процессом:

```
python -m taskplanner_analytics  < запрос.json  > ответ.json
```

Установка зависимостей: `pip install -r analytics/requirements.txt`.
Тесты: `python -m pytest` (из папки `analytics`).

## Контракт C# ↔ Python, версия схемы 1

**Запрос (stdin, UTF-8)** — наблюдения по *завершённым* задачам. Фактическое время уже очищено
от периодов бездействия (это делает C#, ФТ-11).

```json
{
  "schema_version": 1,
  "observations": [
    { "task_id": "7c1e…", "category": "Учёба", "estimate_min": 60, "actual_min": 75 },
    { "task_id": "9a20…", "category": null,    "estimate_min": null, "actual_min": 20.5 }
  ]
}
```

| Поле | Тип | Смысл |
|---|---|---|
| `category` | строка или `null` | `null` → группа «Без категории» |
| `estimate_min` | число ≥ 0 или `null` | оценка; `null` = 0 (задача без оценки) |
| `actual_min` | число ≥ 0 | сумма минут рабочих сессий |

**Ответ (stdout, UTF-8), код возврата 0:**

```json
{
  "schema_version": 1,
  "groups": [
    { "category": "Учёба", "observations": 1, "estimate_total_min": 60, "actual_total_min": 75,
      "factor": 1.25, "median_ratio": 1.25, "ratio_std": null }
  ],
  "overall": { "category": "Все задачи", "observations": 2, "...": "..." }
}
```

* `factor` = Σ`actual_min` / Σ`estimate_min` по группе. При Σ`estimate_min` = 0 — `null` (не вычисляется).
* `median_ratio`, `ratio_std` — медиана и разброс отношений факт/оценка (по задачам с оценкой) — показывают,
  насколько устойчив коэффициент.

**Ошибка:** код возврата 2 (запрос не по контракту) или 1 (сбой расчёта), в stdout —
`{"schema_version": 1, "error": "текст"}`. Приложение показывает этот текст на экране «Аналитика»,
остальные данные остаются доступны.
