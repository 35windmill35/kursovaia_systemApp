using Microsoft.EntityFrameworkCore;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.Data;

/// <summary>
/// Репозиторий задач на EF Core. На каждую операцию создаётся короткоживущий контекст
/// (IDbContextFactory) — так безопасно для долго работающего WPF-приложения.
/// Возвращаемые объекты не отслеживаются; изменения сохраняются через Update.
/// </summary>
public sealed class EfTaskRepository(IDbContextFactory<AppDbContext> factory) : ITaskRepository
{
    public async Task<TaskItem?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Tasks.AsNoTracking()
            .Include(t => t.Category)
            .FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    public async Task<IReadOnlyList<TaskItem>> ListAsync(TaskFilter filter, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Tasks.AsNoTracking()
            .Include(t => t.Category)
            .Where(filter.ToExpression())
            .OrderBy(t => t.DueAt == null)
            .ThenBy(t => t.DueAt)
            .ThenByDescending(t => t.Priority)
            .ThenBy(t => t.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task AddAsync(TaskItem task, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Tasks.Add(Detached(task));
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(TaskItem task, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Tasks.Update(Detached(task));
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // Подзадачи, зависимости, слоты плана, ресурсы и сессии удаляются каскадом на стороне БД.
        await db.Tasks.Where(t => t.Id == id).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<Category>> ListCategoriesAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Categories.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);
    }

    public async Task<Category?> FindCategoryByNameAsync(string name, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var lower = name.ToLower();
        return await db.Categories.AsNoTracking().FirstOrDefaultAsync(c => c.Name.ToLower() == lower, ct);
    }

    public async Task AddCategoryAsync(Category category, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Categories.Add(category);
        await db.SaveChangesAsync(ct);
    }

    public async Task RenameCategoryAsync(Guid id, string name, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Categories.Where(c => c.Id == id).ExecuteUpdateAsync(u => u.SetProperty(c => c.Name, name), ct);
    }

    /// <summary>У задач категория сбрасывается внешним ключом ON DELETE SET NULL.</summary>
    public async Task DeleteCategoryAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Categories.Where(c => c.Id == id).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Копия задачи без навигационных свойств, чтобы EF Core не пытался
    /// вставить/обновить связанную категорию, родителя или подзадачи.
    /// </summary>
    private static TaskItem Detached(TaskItem t) => new()
    {
        Id = t.Id,
        Title = t.Title,
        Description = t.Description,
        DueAt = t.DueAt,
        Priority = t.Priority,
        EstimateMin = t.EstimateMin,
        Status = t.Status,
        RecurrenceRule = t.RecurrenceRule,
        CategoryId = t.CategoryId,
        EnvironmentId = t.EnvironmentId,
        ParentId = t.ParentId,
        PostponeCount = t.PostponeCount,
        CreatedAt = t.CreatedAt,
        CompletedAt = t.CompletedAt
    };
}
