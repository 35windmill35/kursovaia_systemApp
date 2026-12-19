import json
import subprocess
import sys
from pathlib import Path

import pytest

from taskplanner_analytics import SCHEMA_VERSION
from taskplanner_analytics.factors import NO_CATEGORY, ContractError, compute

ROOT = Path(__file__).resolve().parents[1]


def request(*observations):
    return {"schema_version": SCHEMA_VERSION, "observations": list(observations)}


def obs(category, estimate, actual, task_id="t"):
    return {"task_id": task_id, "category": category, "estimate_min": estimate, "actual_min": actual}


def group(result, category):
    return next(g for g in result["groups"] if g["category"] == category)


def test_example_from_spec_60_vs_75_gives_1_25():
    result = compute(request(obs("Учёба", 60, 75)))
    g = group(result, "Учёба")
    assert g["factor"] == 1.25
    assert g["observations"] == 1


def test_factor_is_ratio_of_sums_not_mean_of_ratios():
    # 30→60 (×2) и 90→90 (×1): отношение сумм 150/120 = 1.25, среднее отношений было бы 1.5
    result = compute(request(obs("Работа", 30, 60), obs("Работа", 90, 90)))
    g = group(result, "Работа")
    assert g["factor"] == 1.25
    assert g["median_ratio"] == 1.5
    assert g["estimate_total_min"] == 120
    assert g["actual_total_min"] == 150


def test_groups_by_category_and_overall():
    result = compute(request(obs("A", 60, 60), obs("B", 60, 120), obs(None, 30, 30)))
    assert [g["category"] for g in result["groups"]] == sorted(["A", "B", NO_CATEGORY])
    assert result["overall"]["observations"] == 3
    assert result["overall"]["factor"] == round(210 / 150, 3)


def test_zero_estimate_sum_gives_null_factor():
    result = compute(request(obs("Без оценок", None, 45), obs("Без оценок", 0, 15)))
    g = group(result, "Без оценок")
    assert g["factor"] is None
    assert g["observations"] == 2
    assert g["actual_total_min"] == 60


def test_empty_request():
    result = compute(request())
    assert result["groups"] == []
    assert result["overall"]["factor"] is None


@pytest.mark.parametrize(
    "bad",
    [
        [],
        {"schema_version": 99, "observations": []},
        {"schema_version": SCHEMA_VERSION},
        request({"category": "A", "estimate_min": 10}),          # нет actual_min
        request(obs("A", -5, 10)),
        request(obs("A", "десять", 10)),
        request(obs(5, 10, 10)),
    ],
)
def test_contract_violations(bad):
    with pytest.raises(ContractError):
        compute(bad)


def run_module(stdin: bytes):
    return subprocess.run(
        [sys.executable, "-m", "taskplanner_analytics"], input=stdin, capture_output=True, cwd=ROOT, timeout=60
    )


def test_process_roundtrip_utf8():
    payload = json.dumps(request(obs("Учёба", 60, 75)), ensure_ascii=False).encode("utf-8")
    proc = run_module(payload)
    assert proc.returncode == 0, proc.stderr
    out = json.loads(proc.stdout.decode("utf-8"))
    assert out["schema_version"] == SCHEMA_VERSION
    assert out["groups"][0]["category"] == "Учёба"
    assert out["groups"][0]["factor"] == 1.25


def test_process_reports_errors_as_json():
    proc = run_module(b"{not json")
    assert proc.returncode == 2
    assert "error" in json.loads(proc.stdout.decode("utf-8"))

    proc = run_module(json.dumps({"schema_version": 99, "observations": []}).encode())
    assert proc.returncode == 2
    assert "версия схемы" in json.loads(proc.stdout.decode("utf-8"))["error"]
