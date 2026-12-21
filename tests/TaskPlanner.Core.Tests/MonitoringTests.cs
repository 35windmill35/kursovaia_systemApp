using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Monitoring;
using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

/// <summary>
/// Хранилище сессий, интервалов и периодов фокуса в памяти. EndAsync сессии, как и реализация на EF Core,
/// закрывает открытые интервалы этой сессии (в БД — в одной транзакции).
/// </summary>
public sealed class InMemoryMonitoringStore : IWorkSessionRepository, IActivityRepository, IFocusRepository
{
    public List<WorkSession> Sessions { get; } = new();
    public List<ActivityInterval> Intervals { get; } = new();
    public List<FocusPeriod> Focus { get; } = new();

    Task IWorkSessionRepository.AddAsync(WorkSession session, CancellationToken ct)
    {
        Sessions.Add(session);
        return Task.CompletedTask;
    }

    Task IWorkSessionRepository.EndAsync(Guid sessionId, DateTimeOffset endedAt, CancellationToken ct)
    {
        Intervals.RemoveAll(i => i.SessionId == sessionId && i.EndAt == null && i.StartAt >= endedAt);
        foreach (var i in Intervals.Where(i => i.SessionId == sessionId && i.EndAt == null))
            i.EndAt = endedAt;
        Sessions.Single(s => s.Id == sessionId).EndedAt = endedAt;
        return Task.CompletedTask;
    }

    public Task<WorkSession?> GetOpenAsync(CancellationToken ct = default) =>
        Task.FromResult(Sessions.FirstOrDefault(s => s.EndedAt == null));

    Task<IReadOnlyList<WorkSession>> IWorkSessionRepository.ListAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WorkSession>>(Sessions.ToList());

    // Копии, а не те же объекты: как в БД, трекер не должен видеть «чужие» изменения
    Task IActivityRepository.AddAsync(ActivityInterval interval, CancellationToken ct)
    {
        Intervals.Add(new ActivityInterval
        {
            Id = interval.Id, SessionId = interval.SessionId, Kind = interval.Kind,
            ProcessName = interval.ProcessName, StartAt = interval.StartAt, EndAt = interval.EndAt
        });
        return Task.CompletedTask;
    }

    Task IActivityRepository.EndAsync(Guid intervalId, DateTimeOffset endAt, CancellationToken ct)
    {
        Intervals.Single(i => i.Id == intervalId).EndAt = endAt;
        return Task.CompletedTask;
    }

    Task IActivityRepository.CloseOpenAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct)
    {
        Intervals.RemoveAll(i => i.SessionId == sessionId && i.EndAt == null && i.StartAt >= at);
        foreach (var i in Intervals.Where(i => i.SessionId == sessionId && i.EndAt == null))
            i.EndAt = at;
        return Task.CompletedTask;
    }

    Task IFocusRepository.CloseOpenAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct)
    {
        foreach (var f in Focus.Where(f => f.SessionId == sessionId && f.EndAt == null))
            f.EndAt = at;
        return Task.CompletedTask;
    }

    Task IFocusRepository.AddAsync(FocusPeriod period, CancellationToken ct)
    {
        Focus.Add(new FocusPeriod
        {
            Id = period.Id, SessionId = period.SessionId, StartAt = period.StartAt, PlannedEndAt = period.PlannedEndAt
        });
        return Task.CompletedTask;
    }

    Task IFocusRepository.EndAsync(Guid periodId, DateTimeOffset endAt, bool endedEarly, int blockedCount, CancellationToken ct)
    {
        var p = Focus.Single(f => f.Id == periodId);
        p.EndAt = endAt;
        p.EndedEarly = endedEarly;
        p.BlockedCount = blockedCount;
        return Task.CompletedTask;
    }

    Task<IReadOnlyList<FocusPeriod>> IFocusRepository.ListAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FocusPeriod>>(Focus.Where(f => f.StartAt >= from && f.StartAt < to).ToList());
}

/// <summary>Подделка системной части фокуса: запоминает, что «свернула».</summary>
public sealed class FakeBlocker : IDistractionBlocker
{
    public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string Process, FocusAction Action)> Blocked { get; } = new();

    public bool BlockForeground(string processName, FocusAction action)
    {
        Blocked.Add((MonitoringSettings.NormalizeProcess(processName), action));
        return true;
    }

    public IReadOnlyList<string> BlockRunning(IReadOnlyCollection<string> processNames, FocusAction action)
    {
        var hit = processNames.Where(Running.Contains).ToList();
        Blocked.AddRange(hit.Select(h => (h, action)));
        return hit;
    }
}

public class ActivityTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);
    private static readonly MonitoringSettings Settings = new()
    {
        IdleThreshold = TimeSpan.FromMinutes(5),
        DistractingProcesses = ["Telegram.exe", "discord"]
    };

    private readonly InMemoryMonitoringStore _store = new();
    private readonly Guid _session = Guid.NewGuid();

    /// <summary>Замеры в тестах редкие (раз в минуты), поэтому «сон» — только при часовом разрыве.</summary>
    private ActivityTracker NewTracker(TimeSpan? sleepGap = null) =>
        new(_session, Start, _store, sleepGap ?? TimeSpan.FromMinutes(30));

    private static ActivitySample At(int minutes, string process, int idleSeconds = 0, int seconds = 0) =>
        new(Start.AddMinutes(minutes).AddSeconds(seconds), process, TimeSpan.FromSeconds(idleSeconds));

    [Theory]
    [InlineData("Telegram.exe", true)]
    [InlineData(" TELEGRAM ", true)]
    [InlineData("Discord", true)]
    [InlineData("code", false)]
    [InlineData("", false)]
    public void IsDistracting_IgnoresCaseAndExe(string process, bool expected)
    {
        Assert.Equal(expected, Settings.IsDistracting(process));
    }

    [Fact]
    public void ProtectedPrograms_NeverDistracting()
    {
        var s = Settings with { DistractingProcesses = ["explorer", "TaskPlanner"] };
        Assert.False(s.IsDistracting("explorer.exe"));
        Assert.False(s.IsDistracting("TaskPlanner"));
    }

    [Fact]
    public async Task SameProgram_MergedIntoOneInterval_FromSessionStart()
    {
        var t = NewTracker();
        for (var m = 0; m < 10; m++)
            await t.SampleAsync(At(m, "code", seconds: 5), Settings);

        var i = Assert.Single(_store.Intervals);
        Assert.Equal(ActivityKind.Work, i.Kind);
        Assert.Equal("code", i.ProcessName);
        Assert.Equal(Start, i.StartAt);
        Assert.Null(i.EndAt);
    }

    [Fact]
    public async Task SwitchToDistraction_AndBack_ClosesIntervalsAtSampleTime()
    {
        var t = NewTracker();
        await t.SampleAsync(At(1, "code"), Settings);
        await t.SampleAsync(At(10, "Telegram"), Settings);
        await t.SampleAsync(At(15, "code"), Settings);

        Assert.Equal(new[] { ActivityKind.Work, ActivityKind.Distraction, ActivityKind.Work },
            _store.Intervals.Select(i => i.Kind));
        Assert.Equal(Start.AddMinutes(10), _store.Intervals[0].EndAt);
        Assert.Equal(Start.AddMinutes(15), _store.Intervals[1].EndAt);

        var stats = t.Stats(Start.AddMinutes(20));
        Assert.Equal(TimeSpan.FromMinutes(15), stats.Work);
        Assert.Equal(TimeSpan.FromMinutes(5), stats.Distraction);
        Assert.Equal(0.25, stats.DistractionShare, 3);
        Assert.Equal("telegram", Assert.Single(stats.TopDistractions).Process);
    }

    [Fact]
    public async Task Idle_StartsAtLastInput_AndWorkResumesAtNextInput()
    {
        var t = NewTracker();
        await t.SampleAsync(At(1, "code"), Settings);
        // в 9:20 ввода не было уже 8 минут → бездействие с 9:12
        await t.SampleAsync(At(20, "code", idleSeconds: 8 * 60), Settings);
        // в 9:30 ввод был 30 секунд назад → работа возобновилась в 9:29:30
        await t.SampleAsync(At(30, "code", idleSeconds: 30), Settings);

        Assert.Equal(new[] { ActivityKind.Work, ActivityKind.Idle, ActivityKind.Work }, _store.Intervals.Select(i => i.Kind));
        Assert.Equal(Start.AddMinutes(12), _store.Intervals[0].EndAt);
        Assert.Equal(Start.AddMinutes(12), _store.Intervals[1].StartAt);
        Assert.Equal(Start.AddMinutes(29).AddSeconds(30), _store.Intervals[1].EndAt);

        var stats = t.Stats(Start.AddMinutes(40));
        Assert.Equal(TimeSpan.FromMinutes(17.5), stats.Idle);
        Assert.Equal(TimeSpan.FromMinutes(22.5), stats.Active); // 40 мин − бездействие
    }

    [Fact]
    public async Task Idle_NeverStartsBeforeLastSeenInput()
    {
        var t = NewTracker();
        await t.SampleAsync(At(1, "code"), Settings);
        await t.SampleAsync(At(10, "code", idleSeconds: 10), Settings);       // ввод был в 9:09:50
        await t.SampleAsync(At(11, "code", idleSeconds: 20 * 60), Settings);  // «20 минут без ввода» — противоречит
        Assert.Equal(Start.AddMinutes(9).AddSeconds(50), _store.Intervals[1].StartAt);
        Assert.Equal(ActivityKind.Idle, _store.Intervals[1].Kind);
    }

    [Fact]
    public async Task ShortPause_BelowThreshold_IsStillWork()
    {
        var t = NewTracker();
        await t.SampleAsync(At(1, "code"), Settings);
        await t.SampleAsync(At(5, "code", idleSeconds: 4 * 60), Settings);
        Assert.Single(_store.Intervals);
    }

    [Fact]
    public async Task GapBetweenSamples_CountsAsIdle()
    {
        var t = NewTracker(ActivityTracker.DefaultSleepGap);
        await t.SampleAsync(At(1, "code"), Settings);
        // компьютер спал с 9:01 до 10:01; после пробуждения пользователь сразу работает
        await t.SampleAsync(At(61, "code"), Settings);

        Assert.Equal(new[] { ActivityKind.Work, ActivityKind.Idle, ActivityKind.Work }, _store.Intervals.Select(i => i.Kind));
        Assert.Equal(Start.AddMinutes(1), _store.Intervals[1].StartAt);
        Assert.Equal(TimeSpan.FromMinutes(60), t.Stats(Start.AddMinutes(61)).Idle);
    }

    [Fact]
    public async Task IntervalsAlwaysEndAfterStart()
    {
        var t = NewTracker();
        // переключения чаще, чем раз в секунду, не создают интервалов нулевой длины
        await t.SampleAsync(At(0, "code", seconds: 5), Settings);
        await t.SampleAsync(new ActivitySample(Start.AddSeconds(5.3), "telegram", TimeSpan.Zero), Settings);
        await t.SampleAsync(new ActivitySample(Start.AddSeconds(5.6), "code", TimeSpan.Zero), Settings);
        await t.SampleAsync(At(1, "telegram"), Settings);

        Assert.All(_store.Intervals.Where(i => i.EndAt != null), i => Assert.True(i.EndAt > i.StartAt));
    }

    [Fact]
    public void Stats_FromStoredIntervals_OpenOneCountedUntilNow()
    {
        var intervals = new[]
        {
            new ActivityInterval { Kind = ActivityKind.Work, StartAt = Start, EndAt = Start.AddMinutes(30) },
            new ActivityInterval { Kind = ActivityKind.Distraction, ProcessName = "discord", StartAt = Start.AddMinutes(30), EndAt = Start.AddMinutes(40) },
            new ActivityInterval { Kind = ActivityKind.Idle, StartAt = Start.AddMinutes(40) }
        };
        var s = ActivityStats.Compute(intervals, Start.AddMinutes(50));
        Assert.Equal(TimeSpan.FromMinutes(40), s.Active);
        Assert.Equal(TimeSpan.FromMinutes(10), s.Idle);
        Assert.Equal(0.25, s.DistractionShare, 3);
    }
}

public class SessionMonitoringTests
{
    private readonly InMemoryTaskRepository _tasks = new();
    private readonly InMemoryMonitoringStore _store = new();
    private readonly FakeBlocker _blocker = new();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
    private readonly WorkSessionService _service;
    private readonly TaskService _taskService;

    private static readonly MonitoringSettings Settings = new()
    {
        DistractingProcesses = ["telegram", "steam", "explorer"],
        FocusAction = FocusAction.Minimize
    };

    public SessionMonitoringTests()
    {
        _taskService = new TaskService(_tasks, _clock);
        var environments = new EnvironmentService(new InMemoryEnvironmentRepository(), _tasks);
        _service = new WorkSessionService(_tasks, environments, _store, new FakeProcessLauncher(), _clock,
            _store, _store, _blocker);
    }

    private async Task StartAsync()
    {
        var task = await _taskService.CreateAsync(new TaskDraft { Title = "Курсовая" });
        await _service.StartAsync(task.Id);
    }

    private Task Sample(string process, int idleSeconds = 0) =>
        _service.SampleAsync(new ActivitySample(_clock.Now, process, TimeSpan.FromSeconds(idleSeconds)), Settings);

    /// <summary>Работа в программе <paramref name="minutes"/> минут с замером раз в 30 секунд, как в приложении.</summary>
    private async Task WorkIn(string process, int minutes)
    {
        for (var i = 0; i < minutes * 2; i++)
        {
            _clock.Now = _clock.Now.AddSeconds(30);
            await Sample(process);
        }
    }

    [Fact]
    public async Task EndSession_ClosesOpenIntervalTogetherWithSession()
    {
        await StartAsync();
        await WorkIn("code", 30);
        await WorkIn("telegram", 10);

        var result = await _service.EndAsync(closePrograms: false);

        var session = Assert.Single(_store.Sessions);
        Assert.Equal(_clock.Now, session.EndedAt);
        Assert.All(_store.Intervals, i => Assert.NotNull(i.EndAt));
        Assert.Equal(session.EndedAt, _store.Intervals[^1].EndAt);
        Assert.NotNull(result.Activity);
        // переключение замечено на первом замере в Telegram — через 30 секунд после начала
        Assert.Equal(TimeSpan.FromMinutes(30.5), result.Activity!.Work);
        Assert.Equal(TimeSpan.FromMinutes(9.5), result.Activity.Distraction);

        // после завершения замеры ничего не пишут
        await Sample("code");
        Assert.Equal(2, _store.Intervals.Count);
    }

    [Fact]
    public async Task Recover_ClosesDanglingIntervals_AndTracksFromNow()
    {
        await StartAsync();
        await WorkIn("code", 10);
        await _service.StartFocusAsync(null, Settings);

        // программа «упала»: новый экземпляр службы через час подхватывает открытую сессию
        _clock.Now = _clock.Now.AddHours(1);
        var environments = new EnvironmentService(new InMemoryEnvironmentRepository(), _tasks);
        var restarted = new WorkSessionService(_tasks, environments, _store, new FakeProcessLauncher(), _clock,
            _store, _store, _blocker);
        await restarted.RecoverAsync();

        Assert.True(restarted.Active!.IsRecovered);
        Assert.All(_store.Intervals, i => Assert.Equal(_clock.Now, i.EndAt));
        Assert.Equal(_clock.Now, Assert.Single(_store.Focus).EndAt);
        Assert.False(_store.Focus[0].EndedEarly);

        _clock.Now = _clock.Now.AddSeconds(30);
        await restarted.SampleAsync(new ActivitySample(_clock.Now, "code", TimeSpan.Zero), Settings);
        Assert.Equal(_clock.Now.AddSeconds(-30), _store.Intervals[^1].StartAt); // новый учёт — с момента восстановления
    }

    [Fact]
    public async Task Focus_BlocksRunningAndForeground_ButNotProtected()
    {
        _blocker.Running.UnionWith(["telegram", "explorer", "code"]);
        await StartAsync();
        string? notified = null;
        _service.DistractionBlocked += p => notified = p;

        var touched = await _service.StartFocusAsync(TimeSpan.FromMinutes(25), Settings);
        Assert.Equal(new[] { "telegram" }, touched); // «explorer» защищён, «code» не в списке

        _clock.Now = _clock.Now.AddMinutes(5);
        await Sample("Steam.exe");
        Assert.Equal("steam", notified);
        await Sample("code");
        Assert.Equal(2, _service.Active!.Focus!.BlockedCount);
        Assert.Equal(2, _blocker.Blocked.Count);
    }

    [Fact]
    public async Task Focus_NotEnforced_WhileIdle()
    {
        await StartAsync();
        await _service.StartFocusAsync(null, Settings);
        await Sample("telegram", idleSeconds: 10 * 60); // окно Telegram просто открыто, пользователь отошёл
        Assert.Empty(_blocker.Blocked);
    }

    [Fact]
    public async Task Focus_TurnedOffBeforeTime_IsEarly()
    {
        await StartAsync();
        FocusEndReason? reason = null;
        _service.FocusChanged += r => reason = r;
        await _service.StartFocusAsync(TimeSpan.FromMinutes(25), Settings);
        _clock.Now = _clock.Now.AddMinutes(10);

        await _service.StopFocusAsync();

        var p = Assert.Single(_store.Focus);
        Assert.True(p.EndedEarly);
        Assert.Equal(_clock.Now, p.EndAt);
        Assert.Equal(FocusEndReason.TurnedOff, reason);
        Assert.Null(_service.Active!.Focus);
    }

    [Fact]
    public async Task Focus_TimeUp_IsNotEarly_AndEndsAtPlannedTime()
    {
        await StartAsync();
        var started = _clock.Now;
        await _service.StartFocusAsync(TimeSpan.FromMinutes(25), Settings);
        _clock.Now = _clock.Now.AddMinutes(26);

        await Sample("code");

        var p = Assert.Single(_store.Focus);
        Assert.False(p.EndedEarly);
        Assert.Equal(started.AddMinutes(25), p.EndAt);
        Assert.Null(_service.Active!.Focus);
    }

    [Fact]
    public async Task Focus_UntilEndOfWork_EndedBySession_IsNotEarly()
    {
        await StartAsync();
        await _service.StartFocusAsync(null, Settings);
        _clock.Now = _clock.Now.AddMinutes(40);

        await _service.EndAsync(closePrograms: false);

        var p = Assert.Single(_store.Focus);
        Assert.False(p.EndedEarly);
        Assert.Equal(_clock.Now, p.EndAt);
    }

    [Fact]
    public async Task Focus_RequiresSession_AndOnlyOnce()
    {
        await Assert.ThrowsAsync<ValidationException>(() => _service.StartFocusAsync(null, Settings));
        await StartAsync();
        await _service.StartFocusAsync(null, Settings);
        await Assert.ThrowsAsync<ValidationException>(() => _service.StartFocusAsync(null, Settings));
    }

    [Fact]
    public void FocusStats_CountsEarly()
    {
        var t0 = _clock.Now;
        var stats = FocusStats.Compute(
        [
            new FocusPeriod { StartAt = t0, EndAt = t0.AddMinutes(25), BlockedCount = 2 },
            new FocusPeriod { StartAt = t0.AddHours(1), EndAt = t0.AddHours(1).AddMinutes(5), EndedEarly = true, BlockedCount = 1 }
        ], t0.AddHours(2));
        Assert.Equal(2, stats.Periods);
        Assert.Equal(1, stats.EndedEarly);
        Assert.Equal(0.5, stats.EarlyShare);
        Assert.Equal(3, stats.Blocked);
        Assert.Equal(TimeSpan.FromMinutes(30), stats.Total);
    }
}
