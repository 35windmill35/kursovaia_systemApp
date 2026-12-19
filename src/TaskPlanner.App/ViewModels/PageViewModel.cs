using CommunityToolkit.Mvvm.ComponentModel;
using TaskPlanner.Core.Entities;

namespace TaskPlanner.App.ViewModels;

/// <summary>Базовый класс раздела главного окна.</summary>
public abstract class PageViewModel : ObservableObject
{
    public abstract string Title { get; }

    /// <summary>Вызывается при каждом переходе в раздел — обновить данные.</summary>
    public virtual Task ActivateAsync() => Task.CompletedTask;
}

/// <summary>Раздел, который ещё не реализован.</summary>
public sealed class PlaceholderViewModel(string title, string description) : PageViewModel
{
    public override string Title { get; } = title;
    public string Description { get; } = description;
}

/// <summary>Строка таблицы задач — готовые к показу значения.</summary>
public sealed class TaskRow(TaskItem task, string? parentTitle, DateTimeOffset now, IReadOnlyList<string>? blockers = null)
{
    public TaskItem Task { get; } = task;
    public Guid Id => Task.Id;
    public string Title => Task.Title;
    public string? ParentTitle { get; } = parentTitle;
    public string CategoryName => Task.Category?.Name ?? "—";
    public DateTimeOffset? DueLocal => Task.DueAt?.ToLocalTime();
    public string DueText => DueLocal?.ToString("dd.MM.yyyy HH:mm") ?? "—";
    public string DueTimeText => DueLocal is { } d
        ? (d.Date == now.Date ? d.ToString("HH:mm") : d.ToString("dd.MM HH:mm"))
        : "без срока";
    public string PriorityText => Options.Title(Task.Priority);
    public string EstimateText => Task.EstimateMin is { } m ? $"{m} мин" : "—";
    public string StatusText => Options.Title(Task.Status);
    public bool IsRecurring => Task.RecurrenceRule != null;
    public bool IsDone => Task.IsClosed;
    public bool IsOverdue { get; } = !task.IsClosed && task.DueAt is { } due && due < now;

    /// <summary>Есть незавершённые предшествующие задачи — начинать пока рано.</summary>
    public bool IsBlocked { get; } = !task.IsClosed && blockers is { Count: > 0 };
    public string BlockedByText { get; } = !task.IsClosed && blockers is { Count: > 0 }
        ? string.Join(", ", blockers)
        : string.Empty;
}

/// <summary>Связанная задача в списках «Выполняется после» / «Блокирует».</summary>
public sealed record DependencyItem(Guid Id, string Title, bool IsDone)
{
    public string DisplayTitle => IsDone ? Title + " ✓" : Title;
}

/// <summary>Задача-кандидат для новой связи.</summary>
public sealed record TaskOption(Guid Id, string Title)
{
    public override string ToString() => Title;
}
