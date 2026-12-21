namespace TaskPlanner.Core.Entities;

/// <summary>Категория задач (таблица <c>category</c>).</summary>
public class Category
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
}

/// <summary>Именованный шаблон окружения, например «Учёба» (таблица <c>environment</c>).</summary>
public class TaskEnvironment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public List<Resource> Resources { get; set; } = new();
}

/// <summary>
/// Ресурс окружения (таблица <c>resource</c>). Принадлежит либо шаблону (EnvironmentId),
/// либо конкретной задаче (TaskId) — ровно одно из двух.
/// </summary>
public class Resource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? EnvironmentId { get; set; }
    public Guid? TaskId { get; set; }
    public ResourceType Type { get; set; }

    /// <summary>Путь к программе/файлу/папке, URL или команда.</summary>
    public string Target { get; set; } = string.Empty;
    public string? Args { get; set; }
    public int LaunchOrder { get; set; }
}

/// <summary>Зависимость «successor начинается после predecessor» (таблица <c>dependency</c>).</summary>
public class Dependency
{
    public Guid PredecessorId { get; set; }
    public Guid SuccessorId { get; set; }
}

/// <summary>Интервал плана (таблица <c>plan_slot</c>). IsFixed — закреплён вручную, планировщик его не двигает.</summary>
public class PlanSlot
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public DateTimeOffset StartAt { get; set; }
    public DateTimeOffset EndAt { get; set; }
    public bool IsFixed { get; set; }
}

/// <summary>Фактическая сессия работы над задачей (таблица <c>work_session</c>).</summary>
public class WorkSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public List<ActivityInterval> Intervals { get; set; } = new();
}

/// <summary>Интервал активности внутри сессии (таблица <c>activity_interval</c>).</summary>
public class ActivityInterval
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public ActivityKind Kind { get; set; }
    public DateTimeOffset StartAt { get; set; }
    public DateTimeOffset? EndAt { get; set; }
}

/// <summary>
/// Период режима фокуса внутри сессии (таблица <c>focus_period</c>, ФТ-10).
/// EndedEarly — пользователь выключил фокус раньше запланированного конца (или раньше конца работы).
/// </summary>
public class FocusPeriod
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public DateTimeOffset StartAt { get; set; }

    /// <summary>Запланированный конец; null — «до конца работы».</summary>
    public DateTimeOffset? PlannedEndAt { get; set; }

    public DateTimeOffset? EndAt { get; set; }
    public bool EndedEarly { get; set; }

    /// <summary>Сколько раз режим свернул или закрыл отвлекающую программу.</summary>
    public int BlockedCount { get; set; }
}

/// <summary>Событие, импортированное из календаря (таблица <c>calendar_event</c>).</summary>
public class CalendarEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string CalendarId { get; set; } = string.Empty;
    public string ExternalEventId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTimeOffset StartAt { get; set; }
    public DateTimeOffset EndAt { get; set; }

    /// <summary>
    /// Если событие импортировано как задача (режим «как задачи», ФТ-6) — созданная задача.
    /// Такие события не считаются занятым временем: время под них выделяет планировщик.
    /// </summary>
    public Guid? TaskId { get; set; }
}
