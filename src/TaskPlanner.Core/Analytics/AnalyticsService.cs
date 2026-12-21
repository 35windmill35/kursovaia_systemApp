using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Monitoring;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Planning;
using TaskPlanner.Core.Services;

namespace TaskPlanner.Core.Analytics;

// ------------------------------------------------------------------ контракт с модулем на Python (2.24)

/// <summary>Наблюдение по завершённой задаче — элемент запроса к модулю аналитики.</summary>
public sealed record FactorObservation(Guid TaskId, string? Category, int? EstimateMin, double ActualMin);

/// <summary>Коэффициент по группе (категории). Factor = null — сумма оценок равна нулю, не вычисляется.</summary>
public sealed record FactorGroup(
    string Category, int Observations, double EstimateTotalMin, double ActualTotalMin,
    double? Factor, double? MedianRatio, double? RatioStd);

/// <summary>Ответ модуля аналитики: группы, общий итог или текст ошибки.</summary>
public sealed record FactorResult(IReadOnlyList<FactorGroup> Groups, FactorGroup? Overall, string? Error)
{
    public static FactorResult Fail(string error) => new([], null, error);
    public bool IsSuccess => Error == null;
}

/// <summary>Расчёт поправочных коэффициентов — реализован модулем на Python (запуск отдельным процессом).</summary>
public interface IFactorCalculator
{
    Task<FactorResult> ComputeAsync(IReadOnlyList<FactorObservation> observations, CancellationToken ct = default);
}

// ------------------------------------------------------------------ агрегаты для экрана «Аналитика»

public sealed record EstimateVsActual(Guid TaskId, string Title, string Category, int? EstimateMin, double ActualMin);

public sealed record CategoryTime(string Category, double Minutes);

/// <summary>Доля задач, выполненных в срок: среди завершённых за период задач со сроком.</summary>
public sealed record OnTimeStats(int WithDeadline, int OnTime, int Late, int OpenOverdue)
{
    public double? Share => WithDeadline == 0 ? null : (double)OnTime / WithDeadline;
}

/// <summary>Отчёт за период.</summary>
/// <param name="Heatmap">Минуты работы: [день недели 0 = понедельник, час 0..23].</param>
public sealed record AnalyticsReport(
    DateTimeOffset From,
    DateTimeOffset To,
    double TotalWorkedMin,
    int SessionCount,
    int CompletedCount,
    IReadOnlyList<FactorObservation> Observations,
    IReadOnlyList<EstimateVsActual> EstimateVsActual,
    OnTimeStats OnTime,
    IReadOnlyList<CategoryTime> TimeByCategory,
    double[,] Heatmap,
    ActivityStats? Activity = null,
    FocusStats? Focus = null);

/// <summary>Строка диаграммы Ганта: задача и её запланированные интервалы.</summary>
public sealed record GanttRow(Guid TaskId, string Title, DateTimeOffset Start, DateTimeOffset End,
    IReadOnlyList<TimeInterval> Segments, DateTimeOffset? DueAt, bool IsCritical, bool IsLate);

public sealed record GanttChart(IReadOnlyList<GanttRow> Rows, IReadOnlyList<(Guid Predecessor, Guid Successor)> Links,
    DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// Аналитика (ФТ-9): фактическое время по рабочим сессиям за вычетом бездействия, сравнение с оценками,
/// доля задач в срок, время по категориям, тепловая карта нагрузки, диаграмма Ганта по плану.
/// Поправочные коэффициенты считает модуль на Python (<see cref="IFactorCalculator"/>).
/// </summary>
public sealed class AnalyticsService(
    ITaskRepository tasks,
    IWorkSessionRepository sessions,
    IPlanRepository plans,
    IDependencyRepository dependencies,
    IFactorCalculator factors,
    IClock clock,
    TimeZoneInfo? timeZone = null,
    IFocusRepository? focusPeriods = null)
{
    public const string NoCategory = "Без категории";
    private readonly TimeZoneInfo _zone = timeZone ?? TimeZoneInfo.Local;

    /// <summary>
    /// Фактические минуты сессии внутри окна [from, to): длительность минус интервалы бездействия (ФТ-11).
    /// Незавершённая сессия считается до текущего момента.
    /// </summary>
    public static double ActualMinutes(WorkSession s, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now)
    {
        var start = Max(s.StartedAt, from);
        var end = Min(s.EndedAt ?? now, to);
        if (end <= start)
            return 0;
        var idle = s.Intervals
            .Where(i => i.Kind == ActivityKind.Idle)
            .Select(i => (Start: Max(i.StartAt, start), End: Min(i.EndAt ?? now, end)))
            .Where(i => i.End > i.Start)   // сначала отбросить то, что вне окна, затем строить интервалы
            .Select(i => new TimeInterval(i.Start, i.End));
        var idleMin = IntervalMath.Normalize(idle).Sum(i => i.Duration.TotalMinutes);
        return Math.Max(0, (end - start).TotalMinutes - idleMin);
    }

    public async Task<AnalyticsReport> BuildReportAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        var now = clock.Now;
        var all = await tasks.ListAsync(new TaskFilter { IncludeArchived = true }, ct);
        var byId = all.ToDictionary(t => t.Id);
        string CategoryOf(Guid id) => byId.TryGetValue(id, out var t) ? t.Category?.Name ?? NoCategory : NoCategory;

        // Сессии за период — для нагрузки и распределения по категориям.
        var periodSessions = await sessions.ListAsync(from, to, ct);
        var heatmap = new double[7, 24];
        var byCategory = new Dictionary<string, double>();
        double total = 0;
        foreach (var s in periodSessions)
        {
            var minutes = ActualMinutes(s, from, to, now);
            total += minutes;
            var cat = CategoryOf(s.TaskId);
            byCategory[cat] = byCategory.GetValueOrDefault(cat) + minutes;
            AddToHeatmap(heatmap, s, from, to, now);
        }

        // Завершённые за период задачи: факт — все их сессии за всё время (оценка относится ко всей задаче).
        var completed = all.Where(t => t.Status == TaskItemStatus.Done && t.CompletedAt is { } c && c >= from && c < to).ToList();
        var observations = new List<FactorObservation>();
        var comparison = new List<EstimateVsActual>();
        if (completed.Count > 0)
        {
            var allSessions = await sessions.ListAsync(DateTimeOffset.MinValue.AddYears(1), now.AddDays(1), ct);
            var actualByTask = allSessions.GroupBy(s => s.TaskId)
                .ToDictionary(g => g.Key, g => g.Sum(s => ActualMinutes(s, DateTimeOffset.MinValue.AddYears(1), now, now)));
            foreach (var t in completed.OrderByDescending(t => t.CompletedAt))
            {
                // Задача без единой сессии — фактическое время неизвестно, в расчёт не идёт.
                if (!actualByTask.TryGetValue(t.Id, out var actual) || actual <= 0)
                    continue;
                var cat = t.Category?.Name;
                observations.Add(new FactorObservation(t.Id, cat, t.EstimateMin, Math.Round(actual, 1)));
                comparison.Add(new EstimateVsActual(t.Id, t.Title, cat ?? NoCategory, t.EstimateMin, Math.Round(actual, 1)));
            }
        }

        var withDeadline = completed.Where(t => t.DueAt.HasValue).ToList();
        var onTime = withDeadline.Count(t => t.CompletedAt <= t.DueAt);
        var openOverdue = all.Count(t => !t.IsClosed && t.DueAt is { } due && due < now);

        // ФТ-11: доля времени в посторонних программах (интервалы, обрезанные по окну отчёта)
        var activity = ActivityStats.Compute(periodSessions.SelectMany(s => s.Intervals)
            .Select(i => new ActivityInterval
            {
                Kind = i.Kind,
                ProcessName = i.ProcessName,
                StartAt = Max(i.StartAt, from),
                EndAt = Min(i.EndAt ?? now, to)
            }), now);
        // ФТ-10: включения режима фокуса и досрочные отключения
        FocusStats? focus = focusPeriods != null
            ? FocusStats.Compute(await focusPeriods.ListAsync(from, to, ct), now)
            : null;

        return new AnalyticsReport(from, to, Math.Round(total, 1), periodSessions.Count, completed.Count,
            observations, comparison,
            new OnTimeStats(withDeadline.Count, onTime, withDeadline.Count - onTime, openOverdue),
            byCategory.OrderByDescending(kv => kv.Value).Select(kv => new CategoryTime(kv.Key, Math.Round(kv.Value, 1))).ToList(),
            heatmap, activity, focus);
    }

    /// <summary>Поправочные коэффициенты по наблюдениям отчёта — через модуль на Python.</summary>
    public Task<FactorResult> ComputeFactorsAsync(AnalyticsReport report, CancellationToken ct = default) =>
        factors.ComputeAsync(report.Observations, ct);

    /// <summary>Диаграмма Ганта по текущему плану с зависимостями и критическим путём.</summary>
    public async Task<GanttChart> BuildGanttAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        var all = (await tasks.ListAsync(TaskFilter.All, ct)).ToDictionary(t => t.Id);
        var slots = (await plans.ListSlotsAsync(ct))
            .Where(s => s.EndAt > from && s.StartAt < to && all.ContainsKey(s.TaskId))
            .ToList();
        var graph = new DependencyGraph((await dependencies.ListAsync(ct)).Select(d => (d.PredecessorId, d.SuccessorId)));

        var open = all.Values.Where(t => !t.IsClosed).ToList();
        var critical = graph.CriticalPath(open.ToDictionary(t => t.Id, t => t.EstimateMin ?? DependencyService.DefaultEstimateMin));
        var criticalIds = critical.Path.Count > 1 ? critical.Path.ToHashSet() : [];

        var rows = slots.GroupBy(s => s.TaskId)
            .Select(g =>
            {
                var t = all[g.Key];
                var segments = g.OrderBy(s => s.StartAt).Select(s => new TimeInterval(s.StartAt, s.EndAt)).ToList();
                var end = segments.Max(s => s.End);
                return new GanttRow(t.Id, t.Title, segments.Min(s => s.Start), end, segments, t.DueAt,
                    criticalIds.Contains(t.Id), t.DueAt is { } due && end > due);
            })
            .OrderBy(r => r.Start)
            .ToList();

        var shown = rows.Select(r => r.TaskId).ToHashSet();
        var links = shown.SelectMany(p => graph.SuccessorsOf(p).Where(shown.Contains).Select(s => (p, s))).ToList();
        return new GanttChart(rows, links, from, to);
    }

    /// <summary>Раскладывает фактические минуты сессии по ячейкам «день недели × час» в местном времени.</summary>
    private void AddToHeatmap(double[,] heatmap, WorkSession s, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now)
    {
        var start = Max(s.StartedAt, from);
        var end = Min(s.EndedAt ?? now, to);
        var cursor = start;
        while (cursor < end)
        {
            var local = TimeZoneInfo.ConvertTime(cursor, _zone);
            var hourStart = new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, 0, 0, local.Offset);
            var next = Min(hourStart.AddHours(1), end);
            var minutes = ActualMinutes(s, cursor, next, now);
            var day = ((int)local.DayOfWeek + 6) % 7;   // 0 = понедельник
            heatmap[day, local.Hour] += minutes;
            cursor = next;
        }
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
