using TaskPlanner.Core.Calendar;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Monitoring;
using TaskPlanner.Core.Planning;
using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

/// <summary>
/// Сценарии проверки из промежуточного отчёта (PLAN 4.1) — сквозные, через несколько служб сразу:
/// 1) размещение взаимозависимых задач; 2) повторный импорт календаря;
/// 3) завершение сессии при частично доступном окружении.
/// </summary>
public class ScenarioTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => IntervalAndScheduleTests.At(day, hour, minute);

    // ------------------------------------------------------------------ сценарий 1

    /// <summary>
    /// «Отчёт» ждёт «Сбор данных», «Презентация» ждёт «Отчёт». У «Презентации» самый ранний срок,
    /// но планировщик всё равно ставит её только после предшественников, а цикл связей не допускает.
    /// </summary>
    [Fact]
    public async Task Scenario1_DependentTasks_PlacedInDependencyOrder()
    {
        var clock = new FakeClock(At(21, 9));
        var tasks = new InMemoryTaskRepository();
        var deps = new InMemoryDependencyRepository();
        var plans = new InMemoryPlanRepository();
        var taskService = new TaskService(tasks, clock);
        var dependencies = new DependencyService(deps, tasks);
        var planner = new PlanService(tasks, deps, plans, new InMemorySettingsStore(), clock, IntervalAndScheduleTests.Msk);

        var data = await taskService.CreateAsync(new TaskDraft { Title = "Сбор данных", EstimateMin = 120, DueAt = At(25, 18) });
        var report = await taskService.CreateAsync(new TaskDraft { Title = "Отчёт", EstimateMin = 180, DueAt = At(24, 18) });
        var slides = await taskService.CreateAsync(new TaskDraft { Title = "Презентация", EstimateMin = 60, DueAt = At(21, 12) });
        await dependencies.AddAsync(data.Id, report.Id);
        await dependencies.AddAsync(report.Id, slides.Id);

        // цикл «Презентация → Сбор данных» запрещён
        await Assert.ThrowsAsync<ValidationException>(() => dependencies.AddAsync(slides.Id, data.Id));

        await planner.ReplanAsync();

        DateTimeOffset Start(TaskItem t) => plans.Slots.Where(s => s.TaskId == t.Id).Min(s => s.StartAt);
        DateTimeOffset End(TaskItem t) => plans.Slots.Where(s => s.TaskId == t.Id).Max(s => s.EndAt);
        Assert.True(Start(report) >= End(data), "«Отчёт» начат раньше, чем закончен «Сбор данных»");
        Assert.True(Start(slides) >= End(report), "«Презентация» начата раньше, чем закончен «Отчёт»");
        Assert.Equal(120 + 180 + 60, plans.Slots.Sum(s => (int)(s.EndAt - s.StartAt).TotalMinutes));

        // Срок «Презентации» недостижим — планировщик сообщает об этом, а не нарушает порядок
        Assert.NotNull(planner.LastResult);
        Assert.NotEmpty(planner.LastResult!.Warnings);
    }

    // ------------------------------------------------------------------ сценарий 2

    /// <summary>
    /// Календарь импортируется трижды: повтор без изменений ничего не дублирует, изменённое событие
    /// обновляется, удалённое в источнике — исчезает из плана.
    /// </summary>
    [Fact]
    public async Task Scenario2_RepeatedCalendarImport_NoDuplicates()
    {
        var tasks = new InMemoryTaskRepository();
        var events = new InMemoryCalendarRepository();
        var importer = new CalendarImportService(events, tasks, new FakeClock(At(21, 9)));
        ImportedEvent Ev(string id, int day, int h1, int h2, string title = "Пара") => new(id, title, At(day, h1), At(day, h2));
        Task<CalendarImportResult> Import(params ImportedEvent[] list) =>
            importer.ImportAsync("guap", list, CalendarImportMode.Busy, includeAllDay: false, At(19, 0), At(31, 0));

        var first = await Import(Ev("e1", 22, 9, 11), Ev("e2", 23, 13, 15));
        var again = await Import(Ev("e1", 22, 9, 11), Ev("e2", 23, 13, 15));
        var changed = await Import(Ev("e1", 22, 10, 12, "Пара (перенос)"));

        Assert.Equal(2, first.Added);
        Assert.Equal((0, 0, 0), (again.Added, again.Updated, again.Removed));
        Assert.Equal((0, 1, 1), (changed.Added, changed.Updated, changed.Removed));
        var left = Assert.Single(events.Events);
        Assert.Equal(At(22, 10), left.StartAt);
        Assert.Equal("Пара (перенос)", left.Title);
    }

    // ------------------------------------------------------------------ сценарий 3

    /// <summary>
    /// В окружении три ресурса: файл, которого нет; программа, уже открытая пользователем;
    /// программа, которую запускает планировщик (и она «упрямится» при закрытии).
    /// Работа начинается, несмотря на ошибку; при завершении закрываются только свои программы,
    /// упрямая — только по подтверждению; интервал активности закрывается вместе с сессией.
    /// </summary>
    [Fact]
    public async Task Scenario3_EndSession_WithPartiallyAvailableEnvironment()
    {
        var clock = new FakeClock(At(21, 9));
        var tasks = new InMemoryTaskRepository();
        var envRepo = new InMemoryEnvironmentRepository();
        var store = new InMemoryMonitoringStore();
        var launcher = new FakeProcessLauncher();
        var taskService = new TaskService(tasks, clock);
        var environments = new EnvironmentService(envRepo, tasks);
        var sessions = new WorkSessionService(tasks, environments, store, launcher, clock, store, store, new FakeBlocker());

        var env = await environments.SaveAsync(null, "Курсовая",
        [
            new ResourceDraft(ResourceType.File, "missing-report.docx"),
            new ResourceDraft(ResourceType.Application, "running-browser.exe"),
            new ResourceDraft(ResourceType.Application, "stubborn-editor.exe")
        ]);
        var task = await taskService.CreateAsync(new TaskDraft { Title = "Курсовая работа", EnvironmentId = env.Id });

        var active = await sessions.StartAsync(task.Id);
        Assert.Equal(3, active.Report.Count);
        Assert.Equal(LaunchStatus.Failed, active.Report[0].Outcome.Status);
        Assert.Equal(LaunchStatus.AlreadyRunning, active.Report[1].Outcome.Status);
        var own = Assert.Single(active.OwnProcesses);

        clock.Now = clock.Now.AddMinutes(1);
        await sessions.SampleAsync(new ActivitySample(clock.Now, "stubborn-editor", TimeSpan.Zero), new MonitoringSettings());
        clock.Now = clock.Now.AddMinutes(44);

        var result = await sessions.EndAsync(closePrograms: true);

        Assert.DoesNotContain(42, launcher.CloseRequested); // программа пользователя не тронута
        Assert.Equal(own.ProcessId, Assert.Single(result.StillRunning).ProcessId);
        sessions.ForceClose(result.StillRunning);
        Assert.Contains(own.ProcessId, launcher.Killed);

        var session = Assert.Single(store.Sessions);
        Assert.Equal(TimeSpan.FromMinutes(45), session.EndedAt - session.StartedAt);
        Assert.All(store.Intervals, i => Assert.Equal(session.EndedAt, i.EndAt));
        Assert.Equal(TaskItemStatus.InProgress, (await taskService.GetAsync(task.Id))!.Status);
    }
}
