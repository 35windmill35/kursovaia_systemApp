using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.Core.Abstractions;

/// <summary>Источник текущего времени (подменяется в тестах).</summary>
public interface IClock
{
    DateTimeOffset Now { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset Now => DateTimeOffset.Now;
}

/// <summary>Хранилище задач и категорий. Реализация на EF Core — в TaskPlanner.Data.</summary>
public interface ITaskRepository
{
    Task<TaskItem?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>Задачи, подходящие под фильтр, вместе с категорией.</summary>
    Task<IReadOnlyList<TaskItem>> ListAsync(TaskFilter filter, CancellationToken ct = default);

    Task AddAsync(TaskItem task, CancellationToken ct = default);
    Task UpdateAsync(TaskItem task, CancellationToken ct = default);

    /// <summary>Удаляет задачу вместе со всеми подзадачами, зависимостями и интервалами плана.</summary>
    Task DeleteAsync(Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<Category>> ListCategoriesAsync(CancellationToken ct = default);
    Task<Category?> FindCategoryByNameAsync(string name, CancellationToken ct = default);
    Task AddCategoryAsync(Category category, CancellationToken ct = default);
    Task RenameCategoryAsync(Guid id, string name, CancellationToken ct = default);

    /// <summary>Удаляет категорию; задачи остаются без категории.</summary>
    Task DeleteCategoryAsync(Guid id, CancellationToken ct = default);
}

/// <summary>Хранилище зависимостей между задачами.</summary>
public interface IDependencyRepository
{
    Task<IReadOnlyList<Dependency>> ListAsync(CancellationToken ct = default);
    Task AddAsync(Dependency dependency, CancellationToken ct = default);
    Task RemoveAsync(Guid predecessorId, Guid successorId, CancellationToken ct = default);
}

/// <summary>Подготовка базы данных при запуске приложения.</summary>
public interface IDatabaseInitializer
{
    Task InitializeAsync(CancellationToken ct = default);
}
