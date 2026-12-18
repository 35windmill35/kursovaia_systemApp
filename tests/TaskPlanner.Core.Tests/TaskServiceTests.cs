using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public class TaskServiceTests
{
    private static readonly TimeSpan Msk = TimeSpan.FromHours(3);
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, Msk);

    private readonly InMemoryTaskRepository _repo = new();
    private readonly FakeClock _clock = new(Now);
    private readonly TaskService _service;

    public TaskServiceTests() => _service = new TaskService(_repo, _clock);

    [Fact]
    public async Task Create_TrimsTitle_StoresUtc_AndSetsCreatedAt()
    {
        var due = new DateTimeOffset(2026, 12, 20, 18, 0, 0, Msk);

        var task = await _service.CreateAsync(new TaskDraft { Title = "  Описать модель БД ", DueAt = due, EstimateMin = 60 });

        Assert.Equal("Описать модель БД", task.Title);
        Assert.Equal(TimeSpan.Zero, task.DueAt!.Value.Offset);
        Assert.Equal(due, task.DueAt.Value);
        Assert.Equal(Now.ToUniversalTime(), task.CreatedAt);
        Assert.Equal(TaskItemStatus.New, task.Status);
        Assert.Single(_repo.All);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Create_EmptyTitle_Throws(string title)
    {
        await Assert.ThrowsAsync<ValidationException>(() => _service.CreateAsync(new TaskDraft { Title = title }));
        Assert.Empty(_repo.All);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Create_NonPositiveEstimate_Throws(int estimate)
    {
        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.CreateAsync(new TaskDraft { Title = "Задача", EstimateMin = estimate }));
    }

    [Fact]
    public async Task Create_RecurrenceWithoutDue_Throws()
    {
        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.CreateAsync(new TaskDraft { Title = "Отчёт", RecurrenceRule = "FREQ=WEEKLY" }));
    }

    [Fact]
    public async Task Create_InvalidRecurrence_Throws()
    {
        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.CreateAsync(new TaskDraft { Title = "Отчёт", DueAt = Now, RecurrenceRule = "FREQ=YEARLY" }));
    }

    [Fact]
    public async Task Update_ChangesFields()
    {
        var task = await _service.CreateAsync(new TaskDraft { Title = "Черновик" });

        await _service.UpdateAsync(task.Id, new TaskDraft { Title = "Чистовик", Priority = TaskPriority.High });

        var stored = await _service.GetAsync(task.Id);
        Assert.Equal("Чистовик", stored!.Title);
        Assert.Equal(TaskPriority.High, stored.Priority);
    }

    [Fact]
    public async Task Update_ParentToOwnSubtask_Throws()
    {
        var parent = await _service.CreateAsync(new TaskDraft { Title = "Курсовая" });
        var child = await _service.CreateAsync(new TaskDraft { Title = "Глава 1", ParentId = parent.Id });
        var grandChild = await _service.CreateAsync(new TaskDraft { Title = "Параграф 1.1", ParentId = child.Id });

        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.UpdateAsync(parent.Id, new TaskDraft { Title = "Курсовая", ParentId = grandChild.Id }));
        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.UpdateAsync(parent.Id, new TaskDraft { Title = "Курсовая", ParentId = parent.Id }));
    }

    [Fact]
    public async Task Create_WithMissingParent_Throws()
    {
        await Assert.ThrowsAsync<ValidationException>(() =>
            _service.CreateAsync(new TaskDraft { Title = "Подзадача", ParentId = Guid.NewGuid() }));
    }

    [Fact]
    public async Task Delete_RemovesSubtasks()
    {
        var parent = await _service.CreateAsync(new TaskDraft { Title = "Курсовая" });
        await _service.CreateAsync(new TaskDraft { Title = "Глава 1", ParentId = parent.Id });
        var other = await _service.CreateAsync(new TaskDraft { Title = "Другое" });

        await _service.DeleteAsync(parent.Id);

        Assert.Single(_repo.All);
        Assert.Equal(other.Id, _repo.All.Single().Id);
    }

    [Fact]
    public async Task Complete_NonRecurring_SetsDone_ReturnsNull()
    {
        var task = await _service.CreateAsync(new TaskDraft { Title = "Сдать лабу" });

        var next = await _service.CompleteAsync(task.Id);

        Assert.Null(next);
        Assert.Equal(TaskItemStatus.Done, task.Status);
        Assert.Equal(Now.ToUniversalTime(), task.CompletedAt);
    }

    [Fact]
    public async Task Complete_Recurring_CreatesNextOccurrence()
    {
        var due = new DateTimeOffset(2026, 12, 18, 19, 0, 0, Msk);
        var task = await _service.CreateAsync(new TaskDraft
        {
            Title = "Занятие с учеником", DueAt = due, RecurrenceRule = "freq=weekly", EstimateMin = 90
        });

        var next = await _service.CompleteAsync(task.Id);

        Assert.NotNull(next);
        Assert.Equal(due.AddDays(7), next!.DueAt);
        Assert.Equal("FREQ=WEEKLY", next.RecurrenceRule);
        Assert.Equal(90, next.EstimateMin);
        Assert.Equal(TaskItemStatus.New, next.Status);
        Assert.Equal(2, _repo.All.Count);
    }

    [Fact]
    public async Task Complete_LongOverdueRecurring_NextDueIsInFuture()
    {
        var task = await _service.CreateAsync(new TaskDraft
        {
            Title = "Ежедневный разбор почты", DueAt = Now.AddDays(-10), RecurrenceRule = "FREQ=DAILY"
        });

        var next = await _service.CompleteAsync(task.Id);

        Assert.True(next!.DueAt > Now);
        Assert.True(next.DueAt <= Now.AddDays(1));
    }

    [Fact]
    public async Task Complete_Twice_DoesNotDuplicateRecurrence()
    {
        var task = await _service.CreateAsync(new TaskDraft { Title = "Х", DueAt = Now, RecurrenceRule = "FREQ=DAILY" });

        await _service.CompleteAsync(task.Id);
        var second = await _service.CompleteAsync(task.Id);

        Assert.Null(second);
        Assert.Equal(2, _repo.All.Count);
    }

    [Fact]
    public async Task ArchiveAndRestore()
    {
        var task = await _service.CreateAsync(new TaskDraft { Title = "Старое" });

        await _service.ArchiveAsync(task.Id);
        Assert.Empty(await _service.SearchAsync(TaskFilter.All));
        Assert.Single(await _service.SearchAsync(new TaskFilter { IncludeArchived = true }));

        await _service.RestoreAsync(task.Id);
        Assert.Equal(TaskItemStatus.New, task.Status);
        Assert.Single(await _service.SearchAsync(TaskFilter.All));
    }

    [Fact]
    public async Task Search_ByText_IsCaseInsensitive_AndLooksInDescription()
    {
        await _service.CreateAsync(new TaskDraft { Title = "Метрология", Description = "79 вопросов к ЭКЗАМЕНУ" });
        await _service.CreateAsync(new TaskDraft { Title = "Экзамен по БД" });
        await _service.CreateAsync(new TaskDraft { Title = "Купить продукты" });

        var found = await _service.SearchAsync(new TaskFilter { Text = "экзамен" });

        Assert.Equal(2, found.Count);
    }

    [Fact]
    public async Task Search_ByCategoryAndStatus()
    {
        var study = await _service.GetOrCreateCategoryAsync("Учёба");
        var a = await _service.CreateAsync(new TaskDraft { Title = "A", CategoryId = study.Id });
        await _service.CreateAsync(new TaskDraft { Title = "B", CategoryId = study.Id });
        await _service.CreateAsync(new TaskDraft { Title = "C" });
        await _service.CompleteAsync(a.Id);

        Assert.Equal(2, (await _service.SearchAsync(new TaskFilter { CategoryId = study.Id })).Count);
        Assert.Single(await _service.SearchAsync(new TaskFilter { CategoryId = study.Id, Status = TaskItemStatus.Done }));
    }

    [Fact]
    public async Task GetOrCreateCategory_ReusesExisting_IgnoringCase()
    {
        var first = await _service.GetOrCreateCategoryAsync("Работа");
        var second = await _service.GetOrCreateCategoryAsync(" работа ");

        Assert.Equal(first.Id, second.Id);
        Assert.Single(await _service.GetCategoriesAsync());
    }

    [Fact]
    public async Task GetForDay_ReturnsOverdueAndToday_SortedByDueThenPriority()
    {
        var today = DateOnly.FromDateTime(Now.Date);
        var overdue = await _service.CreateAsync(new TaskDraft { Title = "Просрочено", DueAt = Now.AddDays(-1) });
        var late = await _service.CreateAsync(new TaskDraft { Title = "Вечером", DueAt = Now.AddHours(8) }); // 20:00
        var noonLow = await _service.CreateAsync(new TaskDraft { Title = "Полдень, низкий", DueAt = Now.AddHours(2), Priority = TaskPriority.Low });
        var noonHigh = await _service.CreateAsync(new TaskDraft { Title = "Полдень, высокий", DueAt = Now.AddHours(2), Priority = TaskPriority.High });
        await _service.CreateAsync(new TaskDraft { Title = "Завтра", DueAt = Now.AddDays(1) });
        await _service.CreateAsync(new TaskDraft { Title = "Без срока" });
        var done = await _service.CreateAsync(new TaskDraft { Title = "Уже сделано", DueAt = Now });
        await _service.CompleteAsync(done.Id);

        var list = await _service.GetForDayAsync(today);

        Assert.Equal(new[] { overdue.Id, noonHigh.Id, noonLow.Id, late.Id }, list.Select(t => t.Id).ToArray());
    }
}
