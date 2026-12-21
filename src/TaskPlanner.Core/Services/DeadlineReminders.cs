using TaskPlanner.Core.Entities;

namespace TaskPlanner.Core.Services;

public enum ReminderKind
{
    /// <summary>Срок скоро наступит.</summary>
    Soon,
    /// <summary>Срок только что прошёл.</summary>
    Overdue
}

/// <summary>Напоминание о сроке одной задачи.</summary>
public sealed record DeadlineReminder(Guid TaskId, string Title, DateTimeOffset DueAt, ReminderKind Kind)
{
    /// <summary>Ключ «уже показано»: при переносе срока задача напомнит о себе снова.</summary>
    public string Key => $"{TaskId:N}:{DueAt.UtcTicks}:{Kind}";
}

/// <summary>
/// Выбор задач для системных уведомлений о сроках (ФТ-3, PLAN 1.17).
/// Сама логика не зависит от Windows и проверяется тестами; показ — в TaskPlanner.App.
/// </summary>
public static class DeadlineReminders
{
    /// <summary>
    /// Напоминания, которые пора показать: «скоро» — если срок в пределах <paramref name="lead"/>,
    /// «просрочено» — если срок прошёл не раньше чем <paramref name="overdueWindow"/> назад
    /// (давно просроченные задачи не повторяются при каждом запуске — для них есть сводка).
    /// </summary>
    public static IReadOnlyList<DeadlineReminder> Select(IEnumerable<TaskItem> tasks, DateTimeOffset now,
        TimeSpan lead, TimeSpan overdueWindow, IReadOnlySet<string> alreadyShown)
    {
        var result = new List<DeadlineReminder>();
        foreach (var t in tasks)
        {
            if (t.IsClosed || t.DueAt is not { } due)
                continue;

            DeadlineReminder? r = null;
            if (due <= now && now - due <= overdueWindow)
                r = new DeadlineReminder(t.Id, t.Title, due, ReminderKind.Overdue);
            else if (due > now && lead > TimeSpan.Zero && due - now <= lead)
                r = new DeadlineReminder(t.Id, t.Title, due, ReminderKind.Soon);

            if (r != null && !alreadyShown.Contains(r.Key))
                result.Add(r);
        }
        return result.OrderBy(r => r.DueAt).ToList();
    }

    /// <summary>Сколько открытых задач уже просрочено дольше окна — для сводки при запуске.</summary>
    public static int CountLongOverdue(IEnumerable<TaskItem> tasks, DateTimeOffset now, TimeSpan overdueWindow) =>
        tasks.Count(t => !t.IsClosed && t.DueAt is { } due && now - due > overdueWindow);

    /// <summary>Текст уведомления: «Через 15 мин: Отчёт» / «Срок истёк: Отчёт».</summary>
    public static (string Title, string Text) Format(DeadlineReminder r, DateTimeOffset now)
    {
        if (r.Kind == ReminderKind.Overdue)
            return ("Срок истёк", r.Title);
        var minutes = Math.Max(1, (int)Math.Ceiling((r.DueAt - now).TotalMinutes));
        var left = minutes < 60 ? $"{minutes} мин" : $"{minutes / 60} ч {minutes % 60:00} мин";
        return ($"Срок через {left}", r.Title);
    }
}
