using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;

namespace TaskPlanner.Core.Services;

/// <summary>Ошибка проверки данных, текст показывается пользователю.</summary>
public sealed class ValidationException(string message) : Exception(message);

/// <summary>Данные формы создания/редактирования задачи.</summary>
public sealed record TaskDraft
{
    public string Title { get; init; } = string.Empty;
    public string? Description { get; init; }
    public DateTimeOffset? DueAt { get; init; }
    public TaskPriority Priority { get; init; } = TaskPriority.Normal;
    public int? EstimateMin { get; init; }
    public string? RecurrenceRule { get; init; }
    public Guid? CategoryId { get; init; }
    public Guid? EnvironmentId { get; init; }
    public Guid? ParentId { get; init; }
}

/// <summary>Служба управления задачами (ФТ-1).</summary>
public sealed class TaskService(ITaskRepository repository, IClock clock)
{
    public const int MaxTitleLength = 200;

    public Task<IReadOnlyList<TaskItem>> SearchAsync(TaskFilter filter, CancellationToken ct = default) =>
        repository.ListAsync(filter, ct);

    public Task<TaskItem?> GetAsync(Guid id, CancellationToken ct = default) => repository.GetAsync(id, ct);

    public async Task<TaskItem> CreateAsync(TaskDraft draft, CancellationToken ct = default)
    {
        var task = new TaskItem { CreatedAt = clock.Now.ToUniversalTime() };
        await ApplyDraftAsync(task, draft, ct);
        await repository.AddAsync(task, ct);
        return task;
    }

    public async Task<TaskItem> UpdateAsync(Guid id, TaskDraft draft, CancellationToken ct = default)
    {
        var task = await RequireAsync(id, ct);
        await ApplyDraftAsync(task, draft, ct);
        await repository.UpdateAsync(task, ct);
        return task;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await RequireAsync(id, ct);
        await repository.DeleteAsync(id, ct);
    }

    public async Task SetStatusAsync(Guid id, TaskItemStatus status, CancellationToken ct = default)
    {
        if (status == TaskItemStatus.Done)
        {
            await CompleteAsync(id, ct);
            return;
        }

        var task = await RequireAsync(id, ct);
        task.Status = status;
        task.CompletedAt = null;
        await repository.UpdateAsync(task, ct);
    }

    public Task ArchiveAsync(Guid id, CancellationToken ct = default) =>
        SetStatusAsync(id, TaskItemStatus.Archived, ct);

    public Task RestoreAsync(Guid id, CancellationToken ct = default) =>
        SetStatusAsync(id, TaskItemStatus.New, ct);

    /// <summary>
    /// Отмечает задачу выполненной. Для повторяющейся задачи создаёт и возвращает следующий экземпляр
    /// со сроком, сдвинутым по правилу повторения; иначе возвращает null.
    /// </summary>
    public async Task<TaskItem?> CompleteAsync(Guid id, CancellationToken ct = default)
    {
        var task = await RequireAsync(id, ct);
        if (task.Status == TaskItemStatus.Done)
            return null;

        var now = clock.Now.ToUniversalTime();
        task.Status = TaskItemStatus.Done;
        task.CompletedAt = now;
        await repository.UpdateAsync(task, ct);

        if (!Recurrence.TryParse(task.RecurrenceRule, out var recurrence) || task.DueAt is null)
            return null;

        // Следующий срок — первое наступление по правилу, которое позже текущего момента,
        // чтобы при долгой просрочке не наплодить сразу просроченный экземпляр.
        var nextDue = recurrence.Next(task.DueAt.Value);
        while (nextDue <= now)
            nextDue = recurrence.Next(nextDue);

        var next = new TaskItem
        {
            Title = task.Title,
            Description = task.Description,
            DueAt = nextDue,
            Priority = task.Priority,
            EstimateMin = task.EstimateMin,
            RecurrenceRule = task.RecurrenceRule,
            CategoryId = task.CategoryId,
            EnvironmentId = task.EnvironmentId,
            ParentId = task.ParentId,
            CreatedAt = now
        };
        await repository.AddAsync(next, ct);
        return next;
    }

    /// <summary>
    /// Список на день: невыполненные задачи со сроком до конца указанного дня (включая просроченные),
    /// по возрастанию срока, затем по убыванию приоритета.
    /// </summary>
    public async Task<IReadOnlyList<TaskItem>> GetForDayAsync(DateOnly day, CancellationToken ct = default)
    {
        var offset = clock.Now.Offset;
        var endOfDay = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), offset).ToUniversalTime();

        var tasks = await repository.ListAsync(new TaskFilter { DueBefore = endOfDay }, ct);
        return tasks
            .Where(t => !t.IsClosed)
            .OrderBy(t => t.DueAt)
            .ThenByDescending(t => t.Priority)
            .ToList();
    }

    public Task<IReadOnlyList<Category>> GetCategoriesAsync(CancellationToken ct = default) =>
        repository.ListCategoriesAsync(ct);

    /// <summary>Возвращает категорию с таким названием, создавая её при необходимости.</summary>
    public async Task<Category> GetOrCreateCategoryAsync(string name, CancellationToken ct = default)
    {
        name = name.Trim();
        if (name.Length == 0)
            throw new ValidationException("Название категории не может быть пустым.");

        var existing = await repository.FindCategoryByNameAsync(name, ct);
        if (existing != null)
            return existing;

        var category = new Category { Name = name };
        await repository.AddCategoryAsync(category, ct);
        return category;
    }

    public const int MaxCategoryLength = 100;

    /// <summary>Категории и число задач в каждой (включая архив) — для управления категориями (PLAN 1.7).</summary>
    public async Task<IReadOnlyList<(Category Category, int TaskCount)>> GetCategoryUsageAsync(CancellationToken ct = default)
    {
        var categories = await repository.ListCategoriesAsync(ct);
        var tasks = await repository.ListAsync(new TaskFilter { IncludeArchived = true }, ct);
        var counts = tasks.Where(t => t.CategoryId != null).GroupBy(t => t.CategoryId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());
        return categories.Select(c => (c, counts.GetValueOrDefault(c.Id))).ToList();
    }

    public async Task RenameCategoryAsync(Guid id, string newName, CancellationToken ct = default)
    {
        var name = newName?.Trim() ?? string.Empty;
        if (name.Length == 0)
            throw new ValidationException("Название категории не может быть пустым.");
        if (name.Length > MaxCategoryLength)
            throw new ValidationException($"Название категории длиннее {MaxCategoryLength} символов.");
        var categories = await repository.ListCategoriesAsync(ct);
        if (categories.All(c => c.Id != id))
            throw new ValidationException("Категория не найдена — возможно, её уже удалили.");
        if (categories.Any(c => c.Id != id && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ValidationException($"Категория «{name}» уже есть.");
        await repository.RenameCategoryAsync(id, name, ct);
    }

    /// <summary>Удаляет категорию. Задачи не удаляются — становятся «без категории».</summary>
    public Task DeleteCategoryAsync(Guid id, CancellationToken ct = default) =>
        repository.DeleteCategoryAsync(id, ct);

    private async Task<TaskItem> RequireAsync(Guid id, CancellationToken ct) =>
        await repository.GetAsync(id, ct) ?? throw new ValidationException("Задача не найдена — возможно, её уже удалили.");

    private async Task ApplyDraftAsync(TaskItem task, TaskDraft draft, CancellationToken ct)
    {
        var title = draft.Title?.Trim() ?? string.Empty;
        if (title.Length == 0)
            throw new ValidationException("Введите название задачи.");
        if (title.Length > MaxTitleLength)
            throw new ValidationException($"Название длиннее {MaxTitleLength} символов.");

        if (draft.EstimateMin is <= 0)
            throw new ValidationException("Оценка трудоёмкости должна быть больше нуля.");

        var rule = string.IsNullOrWhiteSpace(draft.RecurrenceRule) ? null : draft.RecurrenceRule.Trim();
        if (rule != null)
        {
            if (!Recurrence.TryParse(rule, out var recurrence))
                throw new ValidationException("Неверное правило повторения.");
            if (draft.DueAt is null)
                throw new ValidationException("Для повторяющейся задачи укажите срок.");
            rule = recurrence.ToString();
        }

        if (draft.ParentId is { } parentId)
            await EnsureValidParentAsync(task.Id, parentId, ct);

        task.Title = title;
        task.Description = string.IsNullOrWhiteSpace(draft.Description) ? null : draft.Description.Trim();
        task.DueAt = draft.DueAt?.ToUniversalTime();
        task.Priority = draft.Priority;
        task.EstimateMin = draft.EstimateMin;
        task.RecurrenceRule = rule;
        task.CategoryId = draft.CategoryId;
        task.EnvironmentId = draft.EnvironmentId;
        task.ParentId = draft.ParentId;
    }

    /// <summary>Родитель должен существовать и не быть самой задачей или её потомком.</summary>
    private async Task EnsureValidParentAsync(Guid taskId, Guid parentId, CancellationToken ct)
    {
        Guid? current = parentId;
        var visited = new HashSet<Guid>();
        while (current is { } id)
        {
            if (id == taskId)
                throw new ValidationException("Задача не может быть подзадачей самой себя или своей подзадачи.");
            if (!visited.Add(id))
                break; // защита от уже испорченных данных

            var node = await repository.GetAsync(id, ct)
                       ?? throw new ValidationException("Родительская задача не найдена.");
            current = node.ParentId;
        }
    }
}
