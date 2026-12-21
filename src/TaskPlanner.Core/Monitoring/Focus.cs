using TaskPlanner.Core.Entities;

namespace TaskPlanner.Core.Monitoring;

/// <summary>Хранилище периодов режима фокуса (таблица focus_period).</summary>
public interface IFocusRepository
{
    Task AddAsync(FocusPeriod period, CancellationToken ct = default);
    Task EndAsync(Guid periodId, DateTimeOffset endAt, bool endedEarly, int blockedCount, CancellationToken ct = default);

    /// <summary>Закрывает период фокуса, оставшийся после аварийного выхода (не досрочно: выключил не пользователь).</summary>
    Task CloseOpenAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default);

    /// <summary>Периоды, начавшиеся в окне [from, to) — для статистики.</summary>
    Task<IReadOnlyList<FocusPeriod>> ListAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}

/// <summary>
/// Системная часть режима фокуса: свернуть или закрыть окна отвлекающей программы.
/// Реализация для Windows — в приложении (Win32 API), в тестах — подделка.
/// </summary>
public interface IDistractionBlocker
{
    /// <summary>Применить действие к окну на переднем плане, если оно принадлежит этой программе. True — применено.</summary>
    bool BlockForeground(string processName, FocusAction action);

    /// <summary>Применить действие ко всем уже открытым окнам программ из списка. Возвращает, к каким программам применено.</summary>
    IReadOnlyList<string> BlockRunning(IReadOnlyCollection<string> processNames, FocusAction action);
}

/// <summary>Состояние включённого режима фокуса.</summary>
public sealed class FocusState
{
    internal FocusState(FocusPeriod period) => Period = period;

    public FocusPeriod Period { get; }
    public int BlockedCount { get; internal set; }

    /// <summary>Программы, которые режим уже сворачивал или закрывал (для подсказки в панели).</summary>
    public HashSet<string> BlockedPrograms { get; } = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan? Remaining(DateTimeOffset now) =>
        Period.PlannedEndAt is { } end ? (end > now ? end - now : TimeSpan.Zero) : null;
}

/// <summary>Почему режим фокуса закончился.</summary>
public enum FocusEndReason
{
    /// <summary>Пользователь выключил раньше времени — досрочно.</summary>
    TurnedOff,
    /// <summary>Истекло запланированное время.</summary>
    TimeUp,
    /// <summary>Работа над задачей завершена.</summary>
    SessionEnded
}

/// <summary>Статистика режима фокуса за период (ФТ-10: досрочные отключения).</summary>
public sealed record FocusStats(int Periods, int EndedEarly, int Blocked, TimeSpan Total)
{
    public double EarlyShare => Periods > 0 ? (double)EndedEarly / Periods : 0;

    public static FocusStats Compute(IEnumerable<FocusPeriod> periods, DateTimeOffset now)
    {
        var list = periods.ToList();
        var total = list.Aggregate(TimeSpan.Zero, (sum, p) =>
            sum + ((p.EndAt ?? now) > p.StartAt ? (p.EndAt ?? now) - p.StartAt : TimeSpan.Zero));
        return new FocusStats(list.Count, list.Count(p => p.EndedEarly), list.Sum(p => p.BlockedCount), total);
    }
}
