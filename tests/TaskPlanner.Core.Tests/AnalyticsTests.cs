using TaskPlanner.Core.Analytics;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Planning;
using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public class AnalyticsTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => IntervalAndScheduleTests.At(day, hour, minute);

    private sealed class FakeFactors : IFactorCalculator
    {
        public IReadOnlyList<FactorObservation>? Received { get; private set; }
        public Task<FactorResult> ComputeAsync(IReadOnlyList<FactorObservation> observations, CancellationToken ct = default)
        {
            Received = observations;
            return Task.FromResult(new FactorResult([], null, null));
        }
    }

    private readonly InMemoryTaskRepository _tasks = new();
    private readonly InMemoryWorkSessionRepository _sessions = new();
    private readonly InMemoryPlanRepository _plans = new();
    private readonly InMemoryDependencyRepository _deps = new();
    private readonly FakeFactors _factors = new();
    private readonly FakeClock _clock = new(At(25, 20));
    private readonly TaskService _taskService;
    private readonly AnalyticsService _service;

    public AnalyticsTests()
    {
        _taskService = new TaskService(_tasks, _clock);
        _service = new AnalyticsService(_tasks, _sessions, _plans, _deps, _factors, _clock, IntervalAndScheduleTests.Msk);
    }

    private WorkSession Session(Guid taskId, DateTimeOffset start, DateTimeOffset? end, params (DateTimeOffset, DateTimeOffset)[] idle)
    {
        var s = new WorkSession { TaskId = taskId, StartedAt = start, EndedAt = end };
        foreach (var (a, b) in idle)
            s.Intervals.Add(new ActivityInterval { SessionId = s.Id, Kind = ActivityKind.Idle, StartAt = a, EndAt = b, ProcessName = "" });
        _sessions.Sessions.Add(s);
        return s;
    }

    [Fact]
    public void ActualMinutes_ExcludesIdle_AndClipsToWindow()
    {
        var s = new WorkSession { StartedAt = At(21, 9), EndedAt = At(21, 11) };
        s.Intervals.Add(new ActivityInterval { Kind = ActivityKind.Idle, StartAt = At(21, 9, 30), EndAt = At(21, 9, 50) });
        s.Intervals.Add(new ActivityInterval { Kind = ActivityKind.Idle, StartAt = At(21, 9, 40), EndAt = At(21, 10) });   // пересекается
        s.Intervals.Add(new ActivityInterval { Kind = ActivityKind.Distraction, StartAt = At(21, 10), EndAt = At(21, 10, 30) }); // не бездействие

        Assert.Equal(120 - 30, AnalyticsService.ActualMinutes(s, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, At(25, 0)));
        Assert.Equal(60 - 30, AnalyticsService.ActualMinutes(s, At(21, 9), At(21, 10), At(25, 0)));
    }

    [Fact]
    public void ActualMinutes_OpenSession_CountsUntilNow()
    {
        var s = new WorkSession { StartedAt = At(25, 19) };
        Assert.Equal(60, AnalyticsService.ActualMinutes(s, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, At(25, 20)));
    }

    [Fact]
    public async Task Report_ObservationsOnTimeCategoriesHeatmap()
    {
        var study = await _taskService.GetOrCreateCategoryAsync("Учёба");
        var a = await _taskService.CreateAsync(new TaskDraft { Title = "Лаба", EstimateMin = 60, CategoryId = study.Id, DueAt = At(23, 18) });
        var b = await _taskService.CreateAsync(new TaskDraft { Title = "Отчёт", EstimateMin = 30, DueAt = At(22, 12) });
        var noSessions = await _taskService.CreateAsync(new TaskDraft { Title = "Сделано без таймера", EstimateMin = 30 });
        var open = await _taskService.CreateAsync(new TaskDraft { Title = "Просрочено", DueAt = At(24, 12) });
        foreach (var t in _tasks.All) if (t.CategoryId == study.Id) t.Category = study;

        Session(a.Id, At(22, 10), At(22, 11, 30), (At(22, 10, 30), At(22, 10, 45)));   // 75 мин факт
        Session(b.Id, At(22, 14), At(22, 14, 45));                                       // 45 мин
        _clock.Now = At(23, 17); await _taskService.CompleteAsync(a.Id);   // в срок
        _clock.Now = At(23, 18); await _taskService.CompleteAsync(b.Id);   // поздно
        await _taskService.CompleteAsync(noSessions.Id);
        _clock.Now = At(25, 20);

        var r = await _service.BuildReportAsync(At(21, 0), At(28, 0));

        Assert.Equal(120, r.TotalWorkedMin);
        Assert.Equal(3, r.CompletedCount);
        Assert.Equal(2, r.Observations.Count);                                // без сессий — не наблюдение
        Assert.Contains(r.Observations, o => o.Category == "Учёба" && o.EstimateMin == 60 && o.ActualMin == 75);
        Assert.Contains(r.Observations, o => o.Category == null && o.ActualMin == 45);
        Assert.Equal((2, 1, 1, 1), (r.OnTime.WithDeadline, r.OnTime.OnTime, r.OnTime.Late, r.OnTime.OpenOverdue));
        Assert.Equal(0.5, r.OnTime.Share);
        Assert.Equal(new[] { ("Учёба", 75.0), (AnalyticsService.NoCategory, 45.0) },
            r.TimeByCategory.Select(c => (c.Category, c.Minutes)).ToArray());
        // 22.12.2026 — вторник (индекс 1): 10:00–11:00 → 45 мин (15 простоя), 11:00–11:30 → 30, 14:00 → 45
        Assert.Equal(45, r.Heatmap[1, 10]);
        Assert.Equal(30, r.Heatmap[1, 11]);
        Assert.Equal(45, r.Heatmap[1, 14]);
        Assert.Equal(120, r.Heatmap.Cast<double>().Sum());

        await _service.ComputeFactorsAsync(r);
        Assert.Same(r.Observations, _factors.Received);
        _ = open;
    }

    [Fact]
    public async Task Gantt_RowsLinksCriticalAndLate()
    {
        var a = await _taskService.CreateAsync(new TaskDraft { Title = "Модель", EstimateMin = 60 });
        var b = await _taskService.CreateAsync(new TaskDraft { Title = "Репозиторий", EstimateMin = 60, DueAt = At(26, 10) });
        var c = await _taskService.CreateAsync(new TaskDraft { Title = "Отдельная", EstimateMin = 30 });
        await _deps.AddAsync(new Dependency { PredecessorId = a.Id, SuccessorId = b.Id });
        _plans.Slots.AddRange([
            new PlanSlot { TaskId = a.Id, StartAt = At(26, 9), EndAt = At(26, 10) },
            new PlanSlot { TaskId = b.Id, StartAt = At(26, 10), EndAt = At(26, 10, 30) },
            new PlanSlot { TaskId = b.Id, StartAt = At(26, 14), EndAt = At(26, 14, 30) },
            new PlanSlot { TaskId = c.Id, StartAt = At(27, 9), EndAt = At(27, 9, 30) }
        ]);

        var g = await _service.BuildGanttAsync(At(25, 0), At(30, 0));

        Assert.Equal(new[] { "Модель", "Репозиторий", "Отдельная" }, g.Rows.Select(r => r.Title).ToArray());
        var repo = g.Rows[1];
        Assert.Equal(2, repo.Segments.Count);
        Assert.Equal((At(26, 10), At(26, 14, 30)), (repo.Start, repo.End));
        Assert.True(repo.IsLate);                            // заканчивается после срока 10:00
        Assert.True(repo.IsCritical && g.Rows[0].IsCritical);
        Assert.False(g.Rows[2].IsCritical);
        Assert.Equal((a.Id, b.Id), Assert.Single(g.Links));
    }
}
