namespace TaskPlanner.Core.Planning;

/// <summary>Полуоткрытый интервал времени [Start, End).</summary>
public readonly record struct TimeInterval
{
    public TimeInterval(DateTimeOffset start, DateTimeOffset end)
    {
        if (end < start)
            throw new ArgumentException("Конец интервала раньше начала.", nameof(end));
        Start = start;
        End = end;
    }

    public DateTimeOffset Start { get; }
    public DateTimeOffset End { get; }
    public TimeSpan Duration => End - Start;
    public bool IsEmpty => End <= Start;

    public bool Overlaps(TimeInterval other) => Start < other.End && other.Start < End;

    public override string ToString() => $"[{Start:dd.MM HH:mm}–{End:HH:mm})";
}

/// <summary>Операции над наборами интервалов.</summary>
public static class IntervalMath
{
    /// <summary>Объединяет пересекающиеся и смежные интервалы, результат отсортирован.</summary>
    public static List<TimeInterval> Normalize(IEnumerable<TimeInterval> intervals)
    {
        var result = new List<TimeInterval>();
        foreach (var i in intervals.Where(i => !i.IsEmpty).OrderBy(i => i.Start))
        {
            if (result.Count > 0 && i.Start <= result[^1].End)
            {
                var last = result[^1];
                result[^1] = new TimeInterval(last.Start, i.End > last.End ? i.End : last.End);
            }
            else
            {
                result.Add(i);
            }
        }
        return result;
    }

    /// <summary>
    /// Вычитает из <paramref name="free"/> все интервалы <paramref name="busy"/> (пересечения учитываются).
    /// Например, рабочие часы минус события календаря и закреплённые слоты.
    /// </summary>
    public static List<TimeInterval> Subtract(IEnumerable<TimeInterval> free, IEnumerable<TimeInterval> busy)
    {
        var busyList = Normalize(busy);
        var result = new List<TimeInterval>();
        foreach (var f in Normalize(free))
        {
            var cursor = f.Start;
            foreach (var b in busyList)
            {
                if (b.End <= cursor) continue;
                if (b.Start >= f.End) break;
                if (b.Start > cursor)
                    result.Add(new TimeInterval(cursor, b.Start));
                if (b.End > cursor)
                    cursor = b.End;
                if (cursor >= f.End) break;
            }
            if (cursor < f.End)
                result.Add(new TimeInterval(cursor, f.End));
        }
        return result;
    }

    /// <summary>Пересечение набора интервалов с окном [from, to).</summary>
    public static List<TimeInterval> Clip(IEnumerable<TimeInterval> intervals, DateTimeOffset from, DateTimeOffset to) =>
        intervals
            .Where(i => i.End > from && i.Start < to)   // сначала отбросить интервалы вне окна
            .Select(i => new TimeInterval(i.Start > from ? i.Start : from, i.End < to ? i.End : to))
            .Where(i => i.Start < i.End)
            .ToList();
}
