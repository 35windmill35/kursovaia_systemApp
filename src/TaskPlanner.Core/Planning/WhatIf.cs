using TaskPlanner.Core.Entities;

namespace TaskPlanner.Core.Planning;

/// <summary>Гипотетическая задача для режима «что если».</summary>
public sealed record HypotheticalTask(
    string Title,
    int? EstimateMin,
    DateTimeOffset? DueAt = null,
    TaskPriority Priority = TaskPriority.Normal);

/// <summary>Что изменить в копии снимка: стратегию и/или добавить задачу.</summary>
public sealed record WhatIfScenario(PlanningStrategyKind? Strategy = null, HypotheticalTask? ExtraTask = null);

/// <summary>Как сценарий меняет окончание задачи.</summary>
public sealed record TaskPlanChange(
    Guid TaskId,
    string Title,
    DateTimeOffset? BaseFinish,
    DateTimeOffset? ScenarioFinish,
    bool BaseLate,
    bool ScenarioLate,
    string Description);

/// <summary>Сравнение плана по текущим настройкам с планом по сценарию.</summary>
public sealed record PlanComparison(
    PlanResult Base,
    PlanResult Scenario,
    IReadOnlyList<TaskPlanChange> Changes,
    int BaseProblemCount,
    int ScenarioProblemCount,
    string? ExtraTaskSummary)
{
    /// <summary>Итог одной строкой: стало лучше, хуже или так же.</summary>
    public string Summary
    {
        get
        {
            var delta = ScenarioProblemCount - BaseProblemCount;
            var verdict = delta switch
            {
                < 0 => $"проблем меньше на {-delta}",
                > 0 => $"проблем больше на {delta}",
                _ => "число проблем не изменилось"
            };
            return $"Сейчас проблем со сроками и временем: {BaseProblemCount}, по сценарию: {ScenarioProblemCount} — {verdict}.";
        }
    }

    /// <summary>Проблема — задача не успевает к сроку, не помещается в горизонт или ждёт незапланированную.</summary>
    private static bool IsProblem(PlanWarningKind kind) => kind != PlanWarningKind.Overdue;

    internal static PlanComparison Create(PlanResult baseResult, PlanResult scenario,
        IReadOnlyList<TaskItem> tasks, Guid? extraTaskId, TimeZoneInfo zone)
    {
        string Fmt(DateTimeOffset? t) =>
            t is { } v ? TimeZoneInfo.ConvertTime(v, zone).ToString("dd.MM HH:mm") : "без плана";

        bool Late(PlanResult r, Guid id) =>
            r.Warnings.Any(w => w.TaskId == id && IsProblem(w.Kind));

        var changes = new List<TaskPlanChange>();
        foreach (var t in tasks.Where(t => t.Id != extraTaskId))
        {
            DateTimeOffset? b = baseResult.Finish.TryGetValue(t.Id, out var bf) ? bf : null;
            DateTimeOffset? s = scenario.Finish.TryGetValue(t.Id, out var sf) ? sf : null;
            var bl = Late(baseResult, t.Id);
            var sl = Late(scenario, t.Id);
            if (b == s && bl == sl)
                continue;

            var status = (bl, sl) switch
            {
                (false, true) => " — перестаёт успевать",
                (true, false) => " — теперь успевает",
                _ => string.Empty
            };
            changes.Add(new TaskPlanChange(t.Id, t.Title, b, s, bl, sl,
                $"«{t.Title}»: окончание {Fmt(b)} → {Fmt(s)}{status}"));
        }

        // Сначала то, что стало хуже, затем то, что лучше, затем просто сдвиги.
        changes = changes
            .OrderBy(c => c.ScenarioLate && !c.BaseLate ? 0 : !c.ScenarioLate && c.BaseLate ? 1 : 2)
            .ThenBy(c => c.ScenarioFinish ?? DateTimeOffset.MaxValue)
            .ToList();

        string? extraSummary = null;
        if (extraTaskId is { } id)
        {
            var title = tasks.First(t => t.Id == id).Title;
            extraSummary = scenario.Finish.TryGetValue(id, out var f)
                ? $"Новая задача «{title}» будет готова к {Fmt(f)}" + (Late(scenario, id) ? ", но не успевает к сроку." : ".")
                : $"Для новой задачи «{title}» не нашлось времени в горизонте планирования.";
        }

        return new PlanComparison(baseResult, scenario, changes,
            baseResult.Warnings.Count(w => IsProblem(w.Kind)),
            scenario.Warnings.Count(w => IsProblem(w.Kind) && w.TaskId != extraTaskId),
            extraSummary);
    }
}
