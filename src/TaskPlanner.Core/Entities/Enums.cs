namespace TaskPlanner.Core.Entities;

/// <summary>Статус задачи.</summary>
public enum TaskItemStatus
{
    New,
    InProgress,
    Done,
    Archived
}

/// <summary>Приоритет задачи (чем больше значение, тем важнее).</summary>
public enum TaskPriority
{
    Low = 1,
    Normal = 2,
    High = 3,
    Critical = 4
}

/// <summary>Тип ресурса рабочего окружения.</summary>
public enum ResourceType
{
    Application,
    File,
    Folder,
    Url,
    Command
}

/// <summary>Вид активности в интервале мониторинга.</summary>
public enum ActivityKind
{
    Work,
    Distraction,
    Idle
}
