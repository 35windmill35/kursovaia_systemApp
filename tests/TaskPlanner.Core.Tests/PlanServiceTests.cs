using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Planning;
using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public class PlanServiceTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => IntervalAndScheduleTests.At(day, hour, minute);

    private readonly InMemoryTaskRepository _tasks = new();
    private readonly InMemoryDependencyRepository _deps = new();
    private readonly InMemoryPlanRepository _plans = new();
    private readonly InMemorySettingsStore _settings = new();
    private readonly FakeClock _clock = new(At(21, 9));
    private readonly TaskService _taskService;
    private readonly PlanService _service;

    public PlanServiceTests()
    {
        _taskService = new TaskService(_tasks, _clock);
        _service = new PlanService(_tasks, _deps, _plans, _settings, _clock, IntervalAndScheduleTests.Msk);
    }

    private Task<TaskItem> NewTask(string title, int estimate = 60, TaskPriority priority = TaskPriority.Normal) =>
        _taskService.CreateAsync(new TaskDraft { Title = title, EstimateMin = estimate, Priority = priority });

    [Fact]
    public async Task Replan_SavesSlots_AndReplacesOldOnes()
    {
        var a = await NewTask("A");

        await _service.ReplanAsync();
        await _service.ReplanAsync();

        var slot = Assert.Single(_plans.Slots);
        Assert.Equal(a.Id, slot.TaskId);
        Assert.Equal(At(21, 9), slot.StartAt);
    }

    [Fact]
    public async Task Replan_KeepsFixedSlots_AndPlansAroundThem()
    {
        var a = await NewTask("A");
        var b = await NewTask("B");
        await _service.ReplanAsync();
        var first = _plans.Slots.OrderBy(s => s.StartAt).First();
        await _service.SetFixedAsync(first.Id, true);

        // Время пошло, но закреплённый слот остался на месте.
        await _service.ReplanAsync();

        Assert.Contains(_plans.Slots, s => s.Id == first.Id && s.IsFixed);
        Assert.Equal(2, _plans.Slots.Count);
        Assert.DoesNotContain(_plans.Slots, s => s.Id != first.Id && s.StartAt < first.EndAt && s.EndAt > first.StartAt);
    }

    [Fact]
    public async Task Replan_SkipsCalendarEvents()
    {
        await NewTask("A");
        _plans.Events.Add(new CalendarEvent { Title = "Пара", CalendarId = "c", ExternalEventId = "1", StartAt = At(21, 9), EndAt = At(21, 10, 30) });

        await _service.ReplanAsync();

        Assert.Equal(At(21, 10, 30), _plans.Slots.Single().StartAt);
    }

    [Fact]
    public async Task Replan_MissedSlot_IncrementsPostponeCountOnce()
    {
        var a = await NewTask("A");
        await _service.ReplanAsync();                 // 09:00–10:00

        _clock.Now = At(21, 10, 30);                  // слот прошёл, задача не выполнена
        await _service.ReplanAsync();
        Assert.Equal(1, (await _taskService.GetAsync(a.Id))!.PostponeCount);

        await _service.ReplanAsync();                 // повторное перепланирование — тот же пропуск не считается
        Assert.Equal(1, (await _taskService.GetAsync(a.Id))!.PostponeCount);
    }

    [Fact]
    public async Task Replan_CompletedTask_LosesFutureSlots()
    {
        var a = await NewTask("A");
        await _service.ReplanAsync();

        await _taskService.CompleteAsync(a.Id);
        await _service.ReplanAsync();

        Assert.Empty(_plans.Slots);
    }

    [Fact]
    public async Task Replan_ReturnsWarnings()
    {
        await _taskService.CreateAsync(new TaskDraft { Title = "Срочно", EstimateMin = 120, DueAt = At(21, 10) });

        var result = await _service.ReplanAsync();

        Assert.Contains(result.Warnings, w => w.Kind == PlanWarningKind.MissesDeadline);
        Assert.Same(result, _service.LastResult);
    }

    [Fact]
    public async Task Agenda_ContainsSlotsAndEventsOfThatDayInOrder()
    {
        await NewTask("Курсовая", 120);
        _plans.Events.Add(new CalendarEvent { Title = "Пара", CalendarId = "c", ExternalEventId = "1", StartAt = At(21, 10), EndAt = At(21, 11, 30) });
        _plans.Events.Add(new CalendarEvent { Title = "Завтра", CalendarId = "c", ExternalEventId = "2", StartAt = At(22, 10), EndAt = At(22, 11) });
        await _service.ReplanAsync();

        var agenda = await _service.GetAgendaAsync(new DateOnly(2026, 12, 21));

        Assert.Equal(new[] { "Курсовая", "Пара", "Курсовая" }, agenda.Select(e => e.Title).ToArray());
        Assert.Equal(AgendaKind.Busy, agenda[1].Kind);
        Assert.Equal(At(21, 11, 30), agenda[2].Start);
    }

    [Fact]
    public async Task SaveSettings_ValidatesAndStores()
    {
        await Assert.ThrowsAsync<ValidationException>(() => _service.SaveSettingsAsync(new PlannerSettings { HorizonDays = 0 }));

        await _service.SaveSettingsAsync(new PlannerSettings { Strategy = PlanningStrategyKind.Eisenhower });
        Assert.Equal(PlanningStrategyKind.Eisenhower, (await _service.GetSettingsAsync()).Strategy);
    }
}

public class WhatIfTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => IntervalAndScheduleTests.At(day, hour, minute);

    private readonly InMemoryTaskRepository _tasks = new();
    private readonly InMemoryPlanRepository _plans = new();
    private readonly FakeClock _clock = new(At(21, 9));
    private readonly TaskService _taskService;
    private readonly PlanService _service;

    public WhatIfTests()
    {
        _taskService = new TaskService(_tasks, _clock);
        _service = new PlanService(_tasks, new InMemoryDependencyRepository(), _plans,
            new InMemorySettingsStore(new PlannerSettings { Strategy = PlanningStrategyKind.Priority }), _clock,
            IntervalAndScheduleTests.Msk);
    }

    [Fact]
    public async Task Preview_DoesNotWriteAnything()
    {
        await _taskService.CreateAsync(new TaskDraft { Title = "A", EstimateMin = 60 });
        await _service.ReplanAsync();
        var before = _plans.Slots.Select(s => (s.Id, s.StartAt)).ToList();

        await _service.PreviewAsync(new WhatIfScenario(ExtraTask: new HypotheticalTask("Гипотетическая", 120)));

        Assert.Equal(before, _plans.Slots.Select(s => (s.Id, s.StartAt)).ToList());
        Assert.Single(_tasks.All);
    }

    [Fact]
    public async Task Preview_OtherStrategy_FixesDeadline()
    {
        // По приоритету «Важная без срока» идёт первой, и «Отчёт» не успевает к 10:30.
        await _taskService.CreateAsync(new TaskDraft { Title = "Важная без срока", EstimateMin = 90, Priority = TaskPriority.Critical });
        await _taskService.CreateAsync(new TaskDraft { Title = "Отчёт", EstimateMin = 60, DueAt = At(21, 10, 30) });

        var cmp = await _service.PreviewAsync(new WhatIfScenario(Strategy: PlanningStrategyKind.EarliestDeadline));

        Assert.Equal(1, cmp.BaseProblemCount);
        Assert.Equal(0, cmp.ScenarioProblemCount);
        var report = cmp.Changes.Single(c => c.Title == "Отчёт");
        Assert.True(report.BaseLate);
        Assert.False(report.ScenarioLate);
        Assert.Contains("теперь успевает", report.Description);
        Assert.Contains("проблем меньше на 1", cmp.Summary);
    }

    [Fact]
    public async Task Preview_ExtraTask_ShowsWhatBreaks()
    {
        await _taskService.CreateAsync(new TaskDraft { Title = "Лаба", EstimateMin = 60, DueAt = At(21, 11) });

        var cmp = await _service.PreviewAsync(new WhatIfScenario(
            ExtraTask: new HypotheticalTask("Срочный созвон", 90, Priority: TaskPriority.Critical)));

        Assert.Contains("Срочный созвон", cmp.ExtraTaskSummary);
        Assert.Contains("10:30", cmp.ExtraTaskSummary);       // 09:00 + 90 мин
        var lab = cmp.Changes.Single();
        Assert.True(lab.ScenarioLate);
        Assert.Contains("перестаёт успевать", lab.Description);
    }

    [Fact]
    public async Task Preview_ValidatesExtraTask()
    {
        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.PreviewAsync(new WhatIfScenario(ExtraTask: new HypotheticalTask(" ", 30))));
    }
}
