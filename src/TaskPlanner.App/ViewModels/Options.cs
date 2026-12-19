using TaskPlanner.Core.Entities;

namespace TaskPlanner.App.ViewModels;

/// <summary>Элемент выпадающего списка: значение и подпись.</summary>
public sealed record Option<T>(T Value, string Title)
{
    public override string ToString() => Title;
}

/// <summary>Элемент списка категорий; Id = null — «без категории» / «все категории».</summary>
public sealed record CategoryOption(Guid? Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Элемент списка родительских задач; Id = null — «нет».</summary>
public sealed record ParentOption(Guid? Id, string Title)
{
    public override string ToString() => Title;
}

/// <summary>Русские подписи для перечислений и готовые наборы вариантов для ComboBox.</summary>
public static class Options
{
    public static IReadOnlyList<Option<TaskPriority>> Priorities { get; } =
    [
        new(TaskPriority.Low, "Низкий"),
        new(TaskPriority.Normal, "Обычный"),
        new(TaskPriority.High, "Высокий"),
        new(TaskPriority.Critical, "Критический")
    ];

    public static IReadOnlyList<Option<TaskItemStatus?>> StatusFilters { get; } =
    [
        new(null, "Все статусы"),
        new(TaskItemStatus.New, "Новые"),
        new(TaskItemStatus.InProgress, "В работе"),
        new(TaskItemStatus.Done, "Выполненные"),
        new(TaskItemStatus.Archived, "Архив")
    ];

    public static IReadOnlyList<Option<string?>> Recurrences { get; } =
    [
        new(null, "Не повторять"),
        new("FREQ=DAILY", "Каждый день"),
        new("FREQ=WEEKLY", "Каждую неделю"),
        new("FREQ=WEEKLY;INTERVAL=2", "Раз в две недели"),
        new("FREQ=MONTHLY", "Каждый месяц")
    ];

    public static string Title(TaskPriority p) => Priorities.First(o => o.Value == p).Title;

    public static string Title(TaskItemStatus s) => s switch
    {
        TaskItemStatus.New => "Новая",
        TaskItemStatus.InProgress => "В работе",
        TaskItemStatus.Done => "Выполнена",
        TaskItemStatus.Archived => "В архиве",
        _ => s.ToString()
    };

    /// <summary>Подходящий вариант повторения; нестандартное правило показывается как есть.</summary>
    public static Option<string?> Recurrence(string? rule) =>
        Recurrences.FirstOrDefault(o => o.Value == rule) ?? new Option<string?>(rule, rule ?? "Не повторять");
}
