using System.Linq.Expressions;
using TaskPlanner.Core.Entities;

namespace TaskPlanner.Core.Services;

/// <summary>
/// Критерии поиска задач. Преобразуется в выражение, которое понимает и EF Core (перевод в SQL),
/// и обычный LINQ to Objects (тесты), — так условие фильтрации описано в одном месте.
/// </summary>
public sealed record TaskFilter
{
    /// <summary>Подстрока в названии или описании (без учёта регистра).</summary>
    public string? Text { get; init; }
    public Guid? CategoryId { get; init; }
    public TaskItemStatus? Status { get; init; }
    public bool IncludeArchived { get; init; }

    /// <summary>Только задачи со сроком не позже указанного момента (UTC).</summary>
    public DateTimeOffset? DueBefore { get; init; }

    /// <summary>Только корневые задачи (без родителя).</summary>
    public bool RootOnly { get; init; }

    public static TaskFilter All { get; } = new();

    public Expression<Func<TaskItem, bool>> ToExpression()
    {
        var text = string.IsNullOrWhiteSpace(Text) ? null : Text.Trim().ToLower();
        var categoryId = CategoryId;
        var status = Status;
        var includeArchived = IncludeArchived || Status == TaskItemStatus.Archived;
        var dueBefore = DueBefore;
        var rootOnly = RootOnly;

        return t =>
            (text == null
                || t.Title.ToLower().Contains(text)
                || (t.Description != null && t.Description.ToLower().Contains(text)))
            && (categoryId == null || t.CategoryId == categoryId)
            && (status == null || t.Status == status)
            && (includeArchived || t.Status != TaskItemStatus.Archived)
            && (dueBefore == null || (t.DueAt != null && t.DueAt <= dueBefore))
            && (!rootOnly || t.ParentId == null);
    }
}
