using System.Text.Json.Serialization;

namespace TaskPlanner.Core.Planning;

/// <summary>Рабочие часы одного дня недели. Start &lt; End, перерыв (если задан) — внутри.</summary>
public sealed record WorkDay(
    TimeOnly Start,
    TimeOnly End,
    TimeOnly? BreakStart = null,
    TimeOnly? BreakEnd = null);

/// <summary>
/// Рабочий график по дням недели (ФТ-4). Дня нет в словаре — выходной.
/// </summary>
public sealed record WorkSchedule
{
    public Dictionary<DayOfWeek, WorkDay> Days { get; init; } = new();

    /// <summary>По умолчанию: будни 09:00–18:00 с обедом 13:00–14:00, выходные свободны.</summary>
    public static WorkSchedule Default => new()
    {
        Days = Enum.GetValues<DayOfWeek>()
            .Where(d => d is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .ToDictionary(d => d, _ => new WorkDay(new TimeOnly(9, 0), new TimeOnly(18, 0),
                new TimeOnly(13, 0), new TimeOnly(14, 0)))
    };

    /// <summary>Проверка графика; возвращает текст ошибки или null.</summary>
    public string? Validate()
    {
        foreach (var (day, w) in Days)
        {
            var name = DayNames.Full(day);
            if (w.End <= w.Start)
                return $"{name}: конец рабочего дня должен быть позже начала.";
            if (w.BreakStart is null != w.BreakEnd is null)
                return $"{name}: укажите и начало, и конец перерыва.";
            if (w.BreakStart is { } bs && w.BreakEnd is { } be &&
                (be <= bs || bs < w.Start || be > w.End))
                return $"{name}: перерыв должен быть внутри рабочего дня.";
        }
        return null;
    }

    /// <summary>
    /// Рабочие интервалы в окне [from, to). Часы задаются по местному времени <paramref name="zone"/>
    /// и переводятся в моменты времени — так корректно учитываются смещения часового пояса.
    /// </summary>
    public List<TimeInterval> WorkingIntervals(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone)
    {
        var result = new List<TimeInterval>();
        var firstDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zone).Date);
        var lastDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, zone).Date);

        for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
        {
            if (!Days.TryGetValue(day.DayOfWeek, out var w))
                continue;

            void Add(TimeOnly s, TimeOnly e)
            {
                if (e > s)
                    result.Add(new TimeInterval(At(day, s, zone), At(day, e, zone)));
            }

            if (w.BreakStart is { } bs && w.BreakEnd is { } be)
            {
                Add(w.Start, bs);
                Add(be, w.End);
            }
            else
            {
                Add(w.Start, w.End);
            }
        }
        return IntervalMath.Clip(result, from, to);
    }

    private static DateTimeOffset At(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
}

/// <summary>Стратегия выбора следующей задачи при планировании (ФТ-4).</summary>
public enum PlanningStrategyKind
{
    /// <summary>Ближайший срок первым (Earliest Deadline First).</summary>
    EarliestDeadline,
    /// <summary>Сначала самые приоритетные.</summary>
    Priority,
    /// <summary>Отношение важности к трудоёмкости: быстрые важные задачи раньше.</summary>
    ValueDensity,
    /// <summary>Матрица Эйзенхауэра: срочное и важное → важное → срочное → остальное.</summary>
    Eisenhower
}

/// <summary>Настройки планировщика, редактируются в разделе «Настройки».</summary>
public sealed record PlannerSettings
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PlanningStrategyKind Strategy { get; init; } = PlanningStrategyKind.EarliestDeadline;

    /// <summary>На сколько дней вперёд строится план.</summary>
    public int HorizonDays { get; init; } = 14;

    /// <summary>Минимальный кусок работы при дроблении задачи, мин.</summary>
    public int MinChunkMin { get; init; } = 30;

    /// <summary>Длительность задачи без оценки, мин.</summary>
    public int DefaultEstimateMin { get; init; } = 30;

    /// <summary>Добавка к приоритету за каждый перенос задачи (aging).</summary>
    public double AgingStep { get; init; } = 0.5;

    /// <summary>«Срочно» для матрицы Эйзенхауэра — срок не позже чем через столько часов.</summary>
    public int UrgentWithinHours { get; init; } = 48;

    public WorkSchedule Schedule { get; init; } = WorkSchedule.Default;

    public string? Validate()
    {
        if (HorizonDays is < 1 or > 90) return "Горизонт планирования — от 1 до 90 дней.";
        if (MinChunkMin is < 5 or > 240) return "Минимальный кусок работы — от 5 до 240 минут.";
        if (DefaultEstimateMin is < 5 or > 600) return "Оценка по умолчанию — от 5 до 600 минут.";
        if (UrgentWithinHours is < 1 or > 720) return "Порог срочности — от 1 до 720 часов.";
        return Schedule.Validate();
    }
}

public static class DayNames
{
    /// <summary>Дни недели в русском порядке — с понедельника.</summary>
    public static readonly DayOfWeek[] Week =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday
    ];

    public static string Full(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "Понедельник",
        DayOfWeek.Tuesday => "Вторник",
        DayOfWeek.Wednesday => "Среда",
        DayOfWeek.Thursday => "Четверг",
        DayOfWeek.Friday => "Пятница",
        DayOfWeek.Saturday => "Суббота",
        _ => "Воскресенье"
    };
}
