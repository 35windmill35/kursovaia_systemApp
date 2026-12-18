namespace TaskPlanner.Core.Entities;

/// <summary>
/// Задача (таблица <c>task</c>). Название класса — TaskItem, чтобы не путать с System.Threading.Tasks.Task.
/// Все моменты времени хранятся в UTC (timestamptz).
/// </summary>
public class TaskItem
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>Срок (UTC).</summary>
    public DateTimeOffset? DueAt { get; set; }

    public TaskPriority Priority { get; set; } = TaskPriority.Normal;

    /// <summary>Оценка трудоёмкости в минутах.</summary>
    public int? EstimateMin { get; set; }

    public TaskItemStatus Status { get; set; } = TaskItemStatus.New;

    /// <summary>Правило повторения в формате RRULE (подмножество RFC 5545), например <c>FREQ=WEEKLY;INTERVAL=1</c>.</summary>
    public string? RecurrenceRule { get; set; }

    public Guid? CategoryId { get; set; }
    public Category? Category { get; set; }

    public Guid? EnvironmentId { get; set; }
    public TaskEnvironment? Environment { get; set; }

    /// <summary>Родительская задача (иерархия подзадач).</summary>
    public Guid? ParentId { get; set; }
    public TaskItem? Parent { get; set; }
    public List<TaskItem> Subtasks { get; set; } = new();

    /// <summary>Сколько раз задачу переносили планировщиком (для aging).</summary>
    public int PostponeCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    public bool IsClosed => Status is TaskItemStatus.Done or TaskItemStatus.Archived;
}
