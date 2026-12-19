using TaskPlanner.Core.Calendar;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Planning;
using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public sealed class InMemoryCalendarRepository : ICalendarRepository
{
    public List<CalendarEvent> Events { get; } = new();

    public Task<IReadOnlyList<CalendarEvent>> ListByCalendarAsync(string calendarId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CalendarEvent>>(Events.Where(e => e.CalendarId == calendarId)
            .Select(Clone).ToList());

    public Task ApplyAsync(IReadOnlyList<CalendarEvent> upsert, IReadOnlyList<Guid> delete, CancellationToken ct = default)
    {
        Events.RemoveAll(e => delete.Contains(e.Id));
        foreach (var e in upsert)
        {
            Events.RemoveAll(x => x.Id == e.Id);
            Events.Add(Clone(e));
        }
        return Task.CompletedTask;
    }

    public Task DeleteCalendarAsync(string calendarId, CancellationToken ct = default)
    {
        Events.RemoveAll(e => e.CalendarId == calendarId);
        return Task.CompletedTask;
    }

    private static CalendarEvent Clone(CalendarEvent e) => new()
    {
        Id = e.Id, CalendarId = e.CalendarId, ExternalEventId = e.ExternalEventId, Title = e.Title,
        StartAt = e.StartAt, EndAt = e.EndAt, TaskId = e.TaskId
    };
}

public class CalendarImportTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => IntervalAndScheduleTests.At(day, hour, minute);
    private static readonly DateTimeOffset From = At(19, 0), To = At(31, 0);

    private readonly InMemoryTaskRepository _tasks = new();
    private readonly InMemoryCalendarRepository _repo = new();
    private readonly CalendarImportService _service;

    public CalendarImportTests() =>
        _service = new CalendarImportService(_repo, _tasks, new FakeClock(At(21, 9)));

    private static ImportedEvent Ev(string id, string title, int day, int h1, int h2, bool allDay = false) =>
        new(id, title, At(day, h1), At(day, h2), allDay);

    private Task<CalendarImportResult> Import(CalendarImportMode mode, params ImportedEvent[] events) =>
        _service.ImportAsync("cal", events, mode, includeAllDay: false, From, To);

    [Fact]
    public async Task ReImport_DoesNotDuplicate()
    {
        var events = new[] { Ev("1", "Пара", 22, 10, 12), Ev("2", "Встреча", 23, 15, 16) };

        var first = await Import(CalendarImportMode.Busy, events);
        var second = await Import(CalendarImportMode.Busy, events);

        Assert.Equal(2, first.Added);
        Assert.Equal((0, 0, 0), (second.Added, second.Updated, second.Removed));
        Assert.Equal(2, _repo.Events.Count);
    }

    [Fact]
    public async Task ChangedEvent_IsUpdated_MissingEvent_IsRemoved()
    {
        await Import(CalendarImportMode.Busy, Ev("1", "Пара", 22, 10, 12), Ev("2", "Встреча", 23, 15, 16));

        var r = await Import(CalendarImportMode.Busy, Ev("1", "Пара (ауд. 52-18)", 22, 11, 13));

        Assert.Equal((0, 1, 1), (r.Added, r.Updated, r.Removed));
        var e = Assert.Single(_repo.Events);
        Assert.Equal("Пара (ауд. 52-18)", e.Title);
        Assert.Equal(At(22, 11), e.StartAt);
    }

    [Fact]
    public async Task EventsOutsideWindow_AreNotRemoved()
    {
        _repo.Events.Add(new CalendarEvent { CalendarId = "cal", ExternalEventId = "old", Title = "Давнее", StartAt = At(1, 10), EndAt = At(1, 11) });

        await Import(CalendarImportMode.Busy, Ev("1", "Пара", 22, 10, 12));

        Assert.Contains(_repo.Events, e => e.ExternalEventId == "old");
    }

    [Fact]
    public async Task AllDayAndInvalid_AreSkipped_ByDefault()
    {
        var r = await Import(CalendarImportMode.Busy,
            Ev("h", "Праздник", 31, 0, 23, allDay: true),
            new ImportedEvent("bad", "Конец раньше начала", At(22, 12), At(22, 11)),
            Ev("ok", "Пара", 22, 10, 12));

        Assert.Equal(1, r.Added);
        Assert.Equal(2, r.Skipped);
    }

    [Fact]
    public async Task TasksMode_CreatesTasks_OnceAndUpdatesDue()
    {
        var r1 = await Import(CalendarImportMode.Tasks, Ev("1", "Сдать лабу", 23, 14, 15));
        var task = Assert.Single(_tasks.All);
        Assert.Equal(1, r1.TasksCreated);
        Assert.Equal(At(23, 15), task.DueAt);
        Assert.Equal(60, task.EstimateMin);
        Assert.Equal(task.Id, _repo.Events.Single().TaskId);

        var r2 = await Import(CalendarImportMode.Tasks, Ev("1", "Сдать лабу", 24, 14, 15));   // перенесли на день

        Assert.Equal(0, r2.TasksCreated);
        Assert.Single(_tasks.All);
        Assert.Equal(At(24, 15), _tasks.All.Single().DueAt);
    }

    [Fact]
    public async Task TasksMode_RemovedEvent_ArchivesTask()
    {
        await Import(CalendarImportMode.Tasks, Ev("1", "Сдать лабу", 23, 14, 15));

        await Import(CalendarImportMode.Tasks);

        Assert.Equal(TaskItemStatus.Archived, _tasks.All.Single().Status);
        Assert.Empty(_repo.Events);
    }

    [Fact]
    public async Task SwitchToBusy_UnlinksTasks()
    {
        await Import(CalendarImportMode.Tasks, Ev("1", "Сдать лабу", 23, 14, 15));

        await Import(CalendarImportMode.Busy, Ev("1", "Сдать лабу", 23, 14, 15));

        Assert.Null(_repo.Events.Single().TaskId);
        Assert.Single(_tasks.All); // задача остаётся — её мог менять пользователь
    }
}

public class CalendarSyncTests
{
    private sealed class FakeReader : ICalendarSourceReader
    {
        public Dictionary<string, IReadOnlyList<ImportedEvent>> Sources { get; } = new();

        public Task<IReadOnlyList<ImportedEvent>> ReadAsync(string source, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
            Sources.TryGetValue(source, out var e) ? Task.FromResult(e) : throw new FileNotFoundException("Файл не найден: " + source);
    }

    private sealed class MemoryStore : ICalendarSubscriptionStore
    {
        public List<CalendarSubscription> Items { get; private set; } = new();
        public Task<IReadOnlyList<CalendarSubscription>> LoadAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CalendarSubscription>>(Items.ToList());
        public Task SaveAsync(IReadOnlyList<CalendarSubscription> s, CancellationToken ct = default)
        {
            Items = s.ToList();
            return Task.CompletedTask;
        }
    }

    private static DateTimeOffset At(int day, int hour) => IntervalAndScheduleTests.At(day, hour);

    private readonly FakeReader _reader = new();
    private readonly MemoryStore _store = new();
    private readonly InMemoryCalendarRepository _repo = new();
    private readonly CalendarSyncService _service;

    public CalendarSyncTests()
    {
        var clock = new FakeClock(At(21, 9));
        _service = new CalendarSyncService(_store, _reader,
            new CalendarImportService(_repo, new InMemoryTaskRepository(), clock), _repo, new InMemorySettingsStore(), clock);
    }

    [Fact]
    public async Task Add_Sync_Remove()
    {
        _reader.Sources["C:\\ГУАП.ics"] = [new ImportedEvent("1", "Пара", At(22, 10), At(22, 12))];

        var sub = await _service.AddAsync("", "C:\\ГУАП.ics", CalendarImportMode.Busy, false);
        Assert.Equal("ГУАП", sub.Name);
        await Assert.ThrowsAsync<ValidationException>(() => _service.AddAsync("x", "c:\\гуап.ics", CalendarImportMode.Busy, false));

        var result = await _service.SyncAsync(sub.Id);
        Assert.Equal(1, result.Added);
        Assert.NotNull((await _service.ListAsync()).Single().LastImportAt);
        Assert.Equal(sub.CalendarId, _repo.Events.Single().CalendarId);

        await _service.RemoveAsync(sub.Id);
        Assert.Empty(_repo.Events);
        Assert.Empty(await _service.ListAsync());
    }

    [Fact]
    public async Task SyncAll_OneFailure_DoesNotStopOthers()
    {
        _reader.Sources["ok.ics"] = [new ImportedEvent("1", "Пара", At(22, 10), At(22, 12))];
        await _service.AddAsync("Сломанный", "missing.ics", CalendarImportMode.Busy, false);
        await _service.AddAsync("Рабочий", "ok.ics", CalendarImportMode.Busy, false);

        var report = await _service.SyncAllAsync();

        Assert.Contains(report, r => r.Subscription.Name == "Сломанный" && r.Result.StartsWith("ошибка"));
        Assert.Contains(report, r => r.Subscription.Name == "Рабочий" && r.Result.Contains("новых: 1"));
        Assert.Single(_repo.Events);
    }
}

public class TaskCsvTests
{
    private static readonly TimeZoneInfo Msk = IntervalAndScheduleTests.Msk;
    private readonly InMemoryTaskRepository _repo = new();
    private readonly TaskService _tasks;
    private readonly TaskCsvService _csv;

    public TaskCsvTests()
    {
        _tasks = new TaskService(_repo, new FakeClock(IntervalAndScheduleTests.At(21, 9)));
        _csv = new TaskCsvService(_tasks);
    }

    [Fact]
    public void Parse_HandlesQuotesSeparatorsAndNewlines()
    {
        var rows = TaskCsvService.Parse("\uFEFFа;\"б;в\";\"он сказал \"\"да\"\"\"\r\n\"много\nстрок\";2;3\n");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "а", "б;в", "он сказал \"да\"" }, rows[0].ToArray());
        Assert.Equal("много\nстрок", rows[1][0]);
    }

    [Fact]
    public async Task Export_ThenImport_RoundTrips()
    {
        var cat = await _tasks.GetOrCreateCategoryAsync("Учёба");
        await _tasks.CreateAsync(new TaskDraft
        {
            Title = "Отчёт; часть 1", Description = "Строка 1\nСтрока 2", CategoryId = cat.Id,
            DueAt = IntervalAndScheduleTests.At(25, 18), Priority = TaskPriority.High, EstimateMin = 90
        });
        _repo.All.Single().Category = cat;   // EF подгружает категорию; в памяти — вручную

        var csv = await _csv.ExportAsync(false, Msk);
        Assert.StartsWith("Название;Описание;Категория;Срок", csv);
        Assert.Contains("25.12.2026 18:00", csv);

        var target = new InMemoryTaskRepository();
        var importer = new TaskCsvService(new TaskService(target, new FakeClock(IntervalAndScheduleTests.At(21, 9))));
        var result = await importer.ImportAsync(csv, Msk);

        Assert.Equal(1, result.Imported);
        Assert.Empty(result.Errors);
        var t = target.All.Single();
        Assert.Equal("Отчёт; часть 1", t.Title);
        Assert.Equal("Строка 1\nСтрока 2", t.Description);
        Assert.Equal(IntervalAndScheduleTests.At(25, 18), t.DueAt);
        Assert.Equal(TaskPriority.High, t.Priority);
        Assert.Equal(90, t.EstimateMin);
    }

    [Fact]
    public async Task Import_BadRows_AreReported_GoodRowsImported()
    {
        var csv = "Название;Срок;Оценка, мин;Приоритет\n" +
                  "Хорошая;24.12.2026;30;Низкий\n" +
                  "Плохой срок;завтра;;\n" +
                  ";;;\n" +
                  "Без названия?;;-5;\n";

        var r = await _csv.ImportAsync(csv, Msk);

        Assert.Equal(1, r.Imported);
        Assert.Equal(2, r.Errors.Count);
        Assert.Contains("Строка 3", r.Errors[0]);
        Assert.Equal(new TimeSpan(23, 59, 0), TimeZoneInfo.ConvertTime(_repo.All.Single().DueAt!.Value, Msk).TimeOfDay);
    }

    [Fact]
    public async Task Import_WithoutTitleColumn_Throws()
    {
        await Assert.ThrowsAsync<ValidationException>(() => _csv.ImportAsync("Срок;Оценка\n1;2", Msk));
    }
}

public class PlanServiceCalendarTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => IntervalAndScheduleTests.At(day, hour, minute);

    [Fact]
    public async Task EventsImportedAsTasks_DoNotBlockTime_AndMoveSlotPins()
    {
        var tasks = new InMemoryTaskRepository();
        var plans = new InMemoryPlanRepository();
        var clock = new FakeClock(At(21, 9));
        var taskService = new TaskService(tasks, clock);
        var service = new PlanService(tasks, new InMemoryDependencyRepository(), plans, new InMemorySettingsStore(), clock,
            IntervalAndScheduleTests.Msk);
        var t = await taskService.CreateAsync(new TaskDraft { Title = "Лаба", EstimateMin = 60 });
        plans.Events.Add(new CalendarEvent { CalendarId = "c", ExternalEventId = "1", Title = "Лаба", StartAt = At(21, 9), EndAt = At(21, 12), TaskId = t.Id });

        await service.ReplanAsync();
        var slot = plans.Slots.Single();
        Assert.Equal(At(21, 9), slot.StartAt);                                  // событие-задача время не заняло
        Assert.DoesNotContain(await service.GetAgendaAsync(new DateOnly(2026, 12, 21)), e => e.Kind == AgendaKind.Busy);

        await service.MoveSlotAsync(slot.Id, At(22, 15));
        await service.ReplanAsync();

        var moved = plans.Slots.Single();
        Assert.True(moved.IsFixed);
        Assert.Equal((At(22, 15), At(22, 16)), (moved.StartAt, moved.EndAt));
    }
}
