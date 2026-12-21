using CommunityToolkit.Mvvm.ComponentModel;
using TaskPlanner.Core.Entities;

namespace TaskPlanner.App.ViewModels;

/// <summary>Базовый класс раздела главного окна.</summary>
public abstract class PageViewModel : ObservableObject
{
    public abstract string Title { get; }

    /// <summary>Значок раздела в боковой панели (символ шрифта Segoe MDL2 Assets).</summary>
    public virtual string Icon => "\uE8A5";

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

    // --- Для компактной строки списка и карточки задачи ---
    public TaskPriority Priority => Task.Priority;
    public bool HasCategory => Task.Category != null;
    public bool HasParent => ParentTitle != null;
    public bool HasEstimate => Task.EstimateMin != null;
    public bool HasDue => Task.DueAt != null;
    public bool IsArchived => Task.Status == TaskItemStatus.Archived;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Task.Description);
    public string DescriptionText => HasDescription ? Task.Description!.Trim() : "Описания нет.";
    public string RecurrenceText => Options.Recurrence(Task.RecurrenceRule).Title;
    public string CreatedText => Task.CreatedAt == default ? "—" : Task.CreatedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    public string CompletedText => Task.CompletedAt?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "—";
    public string DoneButtonText => IsDone ? "Вернуть в работу" : "Выполнено";

    /// <summary>Срок по-человечески: «сегодня, 18:00», «завтра, 09:00», «просрочено на 2 дн.», «пн, 22.12».</summary>
    public string DueShortText { get; } = FormatDue(task.DueAt?.ToLocalTime(), now.ToLocalTime(), task.IsClosed);

    private static string FormatDue(DateTimeOffset? due, DateTimeOffset now, bool closed)
    {
        if (due is not { } d)
            return string.Empty;
        var days = (d.Date - now.Date).Days;
        var time = d.ToString("HH:mm");
        if (!closed && d < now)
            return days == 0 ? $"просрочено, {time}" : $"просрочено на {-days} дн.";
        return days switch
        {
            0 => $"сегодня, {time}",
            1 => $"завтра, {time}",
            -1 => $"вчера, {time}",
            > 1 and < 7 => d.ToString("ddd, dd.MM HH:mm"),
            _ => d.Year == now.Year ? d.ToString("dd MMM, HH:mm") : d.ToString("dd.MM.yyyy")
        };
    }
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
