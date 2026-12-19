using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public class DependencyServiceTests
{
    private readonly InMemoryTaskRepository _tasks = new();
    private readonly InMemoryDependencyRepository _deps = new();
    private readonly TaskService _taskService;
    private readonly DependencyService _service;

    public DependencyServiceTests()
    {
        _taskService = new TaskService(_tasks, new FakeClock(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.FromHours(3))));
        _service = new DependencyService(_deps, _tasks);
    }

    private async Task<Guid> NewTask(string title, int? estimate = null) =>
        (await _taskService.CreateAsync(new TaskDraft { Title = title, EstimateMin = estimate })).Id;

    [Fact]
    public async Task Add_StoresDependency()
    {
        var model = await NewTask("Модель БД");
        var repo = await NewTask("Репозиторий");

        await _service.AddAsync(model, repo);

        var forRepo = await _service.GetForTaskAsync(repo);
        Assert.Equal("Модель БД", Assert.Single(forRepo.Predecessors).Title);
        Assert.Empty(forRepo.Successors);
        Assert.Equal("Репозиторий", Assert.Single((await _service.GetForTaskAsync(model)).Successors).Title);
    }

    [Fact]
    public async Task Add_Self_Throws()
    {
        var a = await NewTask("A");
        await Assert.ThrowsAsync<ValidationException>(() => _service.AddAsync(a, a));
    }

    [Fact]
    public async Task Add_Duplicate_Throws()
    {
        var a = await NewTask("A");
        var b = await NewTask("B");
        await _service.AddAsync(a, b);

        await Assert.ThrowsAsync<ValidationException>(() => _service.AddAsync(a, b));
        Assert.Single(_deps.All);
    }

    [Fact]
    public async Task Add_Cycle_Throws_WithReadablePath()
    {
        var a = await NewTask("Спроектировать");
        var b = await NewTask("Реализовать");
        var c = await NewTask("Протестировать");
        await _service.AddAsync(a, b);
        await _service.AddAsync(b, c);

        var ex = await Assert.ThrowsAsync<ValidationException>(() => _service.AddAsync(c, a));

        Assert.Contains("«Спроектировать» → «Реализовать» → «Протестировать» → «Спроектировать»", ex.Message);
        Assert.Equal(2, _deps.All.Count);
    }

    [Fact]
    public async Task Add_MissingTask_Throws()
    {
        var a = await NewTask("A");
        await Assert.ThrowsAsync<ValidationException>(() => _service.AddAsync(a, Guid.NewGuid()));
        await Assert.ThrowsAsync<ValidationException>(() => _service.AddAsync(Guid.NewGuid(), a));
    }

    [Fact]
    public async Task Remove_DeletesEdge()
    {
        var a = await NewTask("A");
        var b = await NewTask("B");
        await _service.AddAsync(a, b);

        await _service.RemoveAsync(a, b);

        Assert.Empty(_deps.All);
        await _service.AddAsync(b, a); // теперь обратная связь допустима
    }

    [Fact]
    public async Task GetBlockers_ListsOnlyOpenPredecessors()
    {
        var design = await NewTask("Дизайн");
        var spec = await NewTask("ТЗ");
        var code = await NewTask("Код");
        await _service.AddAsync(design, code);
        await _service.AddAsync(spec, code);
        await _taskService.CompleteAsync(spec);

        var blockers = await _service.GetBlockersAsync();

        Assert.Equal(new[] { "Дизайн" }, blockers[code].ToArray());
        Assert.False(blockers.ContainsKey(design));

        await _taskService.CompleteAsync(design);
        Assert.False((await _service.GetBlockersAsync()).ContainsKey(code));
    }

    [Fact]
    public async Task CriticalPath_UsesOpenTasksAndDefaultEstimate()
    {
        var a = await NewTask("A", 60);
        var b = await NewTask("B");          // без оценки → 30
        var c = await NewTask("C", 20);
        var done = await NewTask("Сделано", 500);
        await _service.AddAsync(a, b);
        await _service.AddAsync(b, c);
        await _service.AddAsync(done, a);
        await _taskService.CompleteAsync(done);

        var (path, length) = await _service.GetCriticalPathAsync();

        Assert.Equal(new[] { "A", "B", "C" }, path.Select(t => t.Title).ToArray());
        Assert.Equal(60 + DependencyService.DefaultEstimateMin + 20, length);
    }
}
