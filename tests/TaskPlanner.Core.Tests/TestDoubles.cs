using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.Core.Tests;

/// <summary>Часы с заданным временем.</summary>
public sealed class FakeClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset Now { get; set; } = now;
}

/// <summary>План и события календаря в памяти.</summary>
public sealed class InMemoryPlanRepository : TaskPlanner.Core.Planning.IPlanRepository
{
    public List<PlanSlot> Slots { get; } = new();
    public List<CalendarEvent> Events { get; } = new();

    public Task<IReadOnlyList<PlanSlot>> ListSlotsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PlanSlot>>(Slots.ToList());

    public Task ReplaceAutoSlotsAsync(IReadOnlyList<PlanSlot> slots, CancellationToken ct = default)
    {
        Slots.RemoveAll(s => !s.IsFixed);
        Slots.AddRange(slots);
        return Task.CompletedTask;
    }

    public Task SetFixedAsync(Guid slotId, bool isFixed, CancellationToken ct = default)
    {
        Slots.Single(s => s.Id == slotId).IsFixed = isFixed;
        return Task.CompletedTask;
    }

    public Task MoveSlotAsync(Guid slotId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default)
    {
        var slot = Slots.Single(s => s.Id == slotId);
        slot.StartAt = start;
        slot.EndAt = end;
        slot.IsFixed = true;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CalendarEvent>>(Events.Where(e => e.EndAt > from && e.StartAt < to).ToList());
}

/// <summary>Настройки в памяти.</summary>
public sealed class InMemorySettingsStore(TaskPlanner.Core.Planning.PlannerSettings? initial = null)
    : TaskPlanner.Core.Planning.ISettingsStore
{
    public TaskPlanner.Core.Planning.PlannerSettings Current { get; private set; } = initial ?? new();

    public Task<TaskPlanner.Core.Planning.PlannerSettings> LoadAsync(CancellationToken ct = default) => Task.FromResult(Current);

    public Task SaveAsync(TaskPlanner.Core.Planning.PlannerSettings settings, CancellationToken ct = default)
    {
        Current = settings;
        return Task.CompletedTask;
    }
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

    public Task RenameCategoryAsync(Guid id, string name, CancellationToken ct = default)
    {
        _categories.Single(c => c.Id == id).Name = name;
        return Task.CompletedTask;
    }

    public Task DeleteCategoryAsync(Guid id, CancellationToken ct = default)
    {
        _categories.RemoveAll(c => c.Id == id);
        foreach (var t in _tasks.Values.Where(t => t.CategoryId == id))
        {
            t.CategoryId = null;
            t.Category = null;
        }
        return Task.CompletedTask;
    }
}
