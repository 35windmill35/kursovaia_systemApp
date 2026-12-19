using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.Core.Tests;

/// <summary>Часы с заданным временем.</summary>
public sealed class FakeClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset Now { get; set; } = now;
}

/// <summary>Зависимости в памяти.</summary>
public sealed class InMemoryDependencyRepository : IDependencyRepository
{
    private readonly List<Dependency> _items = new();

    public IReadOnlyList<Dependency> All => _items;

    public Task<IReadOnlyList<Dependency>> ListAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Dependency>>(_items.ToList());

    public Task AddAsync(Dependency dependency, CancellationToken ct = default)
    {
        _items.Add(dependency);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid predecessorId, Guid successorId, CancellationToken ct = default)
    {
        _items.RemoveAll(d => d.PredecessorId == predecessorId && d.SuccessorId == successorId);
        return Task.CompletedTask;
    }
}

/// <summary>Репозиторий в памяти; фильтр применяет то же выражение, что и EF Core.</summary>
public sealed class InMemoryTaskRepository : ITaskRepository
{
    private readonly Dictionary<Guid, TaskItem> _tasks = new();
    private readonly List<Category> _categories = new();

    public IReadOnlyCollection<TaskItem> All => _tasks.Values;

    public Task<TaskItem?> GetAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(_tasks.GetValueOrDefault(id));

    public Task<IReadOnlyList<TaskItem>> ListAsync(TaskFilter filter, CancellationToken ct = default)
    {
        var predicate = filter.ToExpression().Compile();
        IReadOnlyList<TaskItem> result = _tasks.Values.Where(predicate).ToList();
        return Task.FromResult(result);
    }

    public Task AddAsync(TaskItem task, CancellationToken ct = default)
    {
        _tasks.Add(task.Id, task);
        return Task.CompletedTask;
    }

    public Task UpdateAsync(TaskItem task, CancellationToken ct = default)
    {
        _tasks[task.Id] = task;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        foreach (var child in _tasks.Values.Where(t => t.ParentId == id).Select(t => t.Id).ToList())
            DeleteAsync(child, ct);
        _tasks.Remove(id);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Category>> ListCategoriesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Category>>(_categories.ToList());

    public Task<Category?> FindCategoryByNameAsync(string name, CancellationToken ct = default) =>
        Task.FromResult(_categories.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)));

    public Task AddCategoryAsync(Category category, CancellationToken ct = default)
    {
        _categories.Add(category);
        return Task.CompletedTask;
    }
}
