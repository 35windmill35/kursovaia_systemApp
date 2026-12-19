using TaskPlanner.Core.Entities;

namespace TaskPlanner.Core.Planning;

/// <summary>Задача глазами планировщика: что осталось сделать и насколько она важна.</summary>
/// <param name="Task">Исходная задача.</param>
/// <param name="RemainingMin">Сколько минут ещё нужно запланировать (оценка минус закреплённые слоты).</param>
/// <param name="EffectivePriority">Приоритет с учётом aging.</param>
public sealed record PlanningItem(TaskItem Task, int RemainingMin, double EffectivePriority);

/// <summary>
/// Стратегия упорядочивания готовых к планированию задач (ФТ-4).
/// Compare &lt; 0 — задачу <paramref name="a"/> планировать раньше.
/// </summary>
public interface IPlanningStrategy
{
    PlanningStrategyKind Kind { get; }
    string Title { get; }
    int Compare(PlanningItem a, PlanningItem b, DateTimeOffset now);
}

public static class PlanningStrategies
{
    public static IPlanningStrategy Create(PlanningStrategyKind kind, PlannerSettings settings) => kind switch
    {
        PlanningStrategyKind.EarliestDeadline => new EarliestDeadlineStrategy(),
        PlanningStrategyKind.Priority => new PriorityStrategy(),
        PlanningStrategyKind.ValueDensity => new ValueDensityStrategy(),
        PlanningStrategyKind.Eisenhower => new EisenhowerStrategy(TimeSpan.FromHours(settings.UrgentWithinHours)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string Title(PlanningStrategyKind kind) => kind switch
    {
        PlanningStrategyKind.EarliestDeadline => "Ближайший срок первым (EDF)",
        PlanningStrategyKind.Priority => "По приоритету",
        PlanningStrategyKind.ValueDensity => "Важность / трудоёмкость",
        PlanningStrategyKind.Eisenhower => "Матрица Эйзенхауэра",
        _ => kind.ToString()
    };

    internal static DateTimeOffset DueOrMax(PlanningItem i) => i.Task.DueAt ?? DateTimeOffset.MaxValue;

    /// <summary>Общий «тай-брейк», чтобы порядок всегда был детерминированным.</summary>
    internal static int TieBreak(PlanningItem a, PlanningItem b)
    {
        var c = DueOrMax(a).CompareTo(DueOrMax(b));
        if (c != 0) return c;
        c = b.EffectivePriority.CompareTo(a.EffectivePriority);
        if (c != 0) return c;
        c = a.Task.CreatedAt.CompareTo(b.Task.CreatedAt);
        return c != 0 ? c : a.Task.Id.CompareTo(b.Task.Id);
    }
}

/// <summary>EDF: раньше срок — раньше в плане; задачи без срока — в конце.</summary>
public sealed class EarliestDeadlineStrategy : IPlanningStrategy
{
    public PlanningStrategyKind Kind => PlanningStrategyKind.EarliestDeadline;
    public string Title => PlanningStrategies.Title(Kind);

    public int Compare(PlanningItem a, PlanningItem b, DateTimeOffset now) => PlanningStrategies.TieBreak(a, b);
}

/// <summary>Сначала самый высокий приоритет (с учётом aging), при равенстве — ближайший срок.</summary>
public sealed class PriorityStrategy : IPlanningStrategy
{
    public PlanningStrategyKind Kind => PlanningStrategyKind.Priority;
    public string Title => PlanningStrategies.Title(Kind);

    public int Compare(PlanningItem a, PlanningItem b, DateTimeOffset now)
    {
        var c = b.EffectivePriority.CompareTo(a.EffectivePriority);
        return c != 0 ? c : PlanningStrategies.TieBreak(a, b);
    }
}

/// <summary>
/// «Важность / трудоёмкость»: приоритет, делённый на оставшиеся часы работы.
/// Короткие важные задачи выполняются раньше длинных (идея WSJF).
/// </summary>
public sealed class ValueDensityStrategy : IPlanningStrategy
{
    public PlanningStrategyKind Kind => PlanningStrategyKind.ValueDensity;
    public string Title => PlanningStrategies.Title(Kind);

    public static double Density(PlanningItem i) => i.EffectivePriority / Math.Max(i.RemainingMin, 1) * 60;

    public int Compare(PlanningItem a, PlanningItem b, DateTimeOffset now)
    {
        var c = Density(b).CompareTo(Density(a));
        return c != 0 ? c : PlanningStrategies.TieBreak(a, b);
    }
}

/// <summary>
/// Матрица Эйзенхауэра. Важно — приоритет «Высокий» и выше (с учётом aging);
/// срочно — срок наступает в пределах порога или уже прошёл.
/// Порядок квадрантов: срочно и важно → важно → срочно → прочее; внутри — по сроку.
/// </summary>
public sealed class EisenhowerStrategy(TimeSpan urgentWithin) : IPlanningStrategy
{
    public PlanningStrategyKind Kind => PlanningStrategyKind.Eisenhower;
    public string Title => PlanningStrategies.Title(Kind);

    public int Quadrant(PlanningItem i, DateTimeOffset now)
    {
        var important = i.EffectivePriority >= (double)TaskPriority.High;
        var urgent = i.Task.DueAt is { } due && due - now <= urgentWithin;
        return (important, urgent) switch
        {
            (true, true) => 1,
            (true, false) => 2,
            (false, true) => 3,
            _ => 4
        };
    }

    public int Compare(PlanningItem a, PlanningItem b, DateTimeOffset now)
    {
        var c = Quadrant(a, now).CompareTo(Quadrant(b, now));
        return c != 0 ? c : PlanningStrategies.TieBreak(a, b);
    }
}
