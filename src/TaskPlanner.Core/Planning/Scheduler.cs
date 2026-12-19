using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.Core.Planning;

/// <summary>Исходные данные для построения плана — неизменяемый снимок.</summary>
public sealed record PlanningInput
{
    public required DateTimeOffset Now { get; init; }
    public required TimeZoneInfo TimeZone { get; init; }
    public required PlannerSettings Settings { get; init; }

    /// <summary>Незакрытые задачи, которые нужно распределить.</summary>
    public required IReadOnlyList<TaskItem> Tasks { get; init; }

    public required DependencyGraph Dependencies { get; init; }

    /// <summary>Задачи, которые уже выполнены (их зависимости считаются выполненными).</summary>
    public IReadOnlySet<Guid> CompletedTaskIds { get; init; } = new HashSet<Guid>();

    /// <summary>Занятое время: события календаря и т. п.</summary>
    public IReadOnlyList<TimeInterval> Busy { get; init; } = [];

    /// <summary>Закреплённые пользователем слоты: их планировщик не двигает.</summary>
    public IReadOnlyList<PlanSlot> FixedSlots { get; init; } = [];
}

public enum PlanWarningKind
{
    /// <summary>Срок уже прошёл.</summary>
    Overdue,
    /// <summary>По плану задача заканчивается позже срока.</summary>
    MissesDeadline,
    /// <summary>Не хватило рабочего времени в горизонте планирования.</summary>
    NoTime,
    /// <summary>Задача ждёт предшественника, которому не нашлось времени.</summary>
    BlockedByUnscheduled
}

public sealed record PlanWarning(Guid TaskId, PlanWarningKind Kind, string Message);

/// <summary>Результат планирования.</summary>
/// <param name="Slots">Новые (незакреплённые) слоты, отсортированы по времени.</param>
/// <param name="Finish">Плановое окончание каждой запланированной задачи.</param>
public sealed record PlanResult(
    IReadOnlyList<PlanSlot> Slots,
    IReadOnlyDictionary<Guid, DateTimeOffset> Finish,
    IReadOnlyList<PlanWarning> Warnings,
    PlanningStrategyKind Strategy)
{
    public bool IsScheduled(Guid taskId) => Finish.ContainsKey(taskId);
}

/// <summary>
/// Планировщик (ФТ-4). Жадное списочное планирование:
/// <list type="number">
/// <item>свободное время = рабочие часы − занятое − закреплённые слоты;</item>
/// <item>«готовы» задачи, у которых все незакрытые предшественники уже запланированы;</item>
/// <item>из готовых стратегия выбирает следующую (с учётом aging), задача ставится в самое раннее
///       свободное время после окончания предшественников, при необходимости дробится на куски не короче минимального;</item>
/// <item>если в горизонте не хватает времени — задача (и всё, что от неё зависит) остаётся без плана с предупреждением;</item>
/// <item>если плановое окончание позже срока — предупреждение о невыполнимом сроке.</item>
/// </list>
/// Чистая функция без обращений к БД — легко тестируется и подходит для режима «что если».
/// </summary>
public static class Scheduler
{
    /// <summary>Шаг сетки: начало плана округляется вверх до 5 минут.</summary>
    public const int GridMinutes = 5;

    public static PlanResult Build(PlanningInput input)
    {
        var settings = input.Settings;
        var strategy = PlanningStrategies.Create(settings.Strategy, settings);
        var start = RoundUp(input.Now);
        var horizonEnd = start.AddDays(settings.HorizonDays);

        // 1. Свободное время.
        var fixedFuture = input.FixedSlots.Where(s => s.EndAt > start).ToList();
        var free = IntervalMath.Subtract(
            input.Settings.Schedule.WorkingIntervals(start, horizonEnd, input.TimeZone),
            input.Busy.Concat(fixedFuture.Select(s => new TimeInterval(s.StartAt, s.EndAt))));

        // 2. Сколько осталось по каждой задаче.
        var tasks = input.Tasks.Where(t => !t.IsClosed).ToDictionary(t => t.Id);
        var items = tasks.Values.ToDictionary(t => t.Id, t =>
        {
            var estimate = t.EstimateMin ?? settings.DefaultEstimateMin;
            var fixedMin = (int)fixedFuture.Where(s => s.TaskId == t.Id).Sum(s => (s.EndAt - s.StartAt).TotalMinutes);
            return new PlanningItem(t, Math.Max(0, estimate - fixedMin),
                (double)t.Priority + settings.AgingStep * t.PostponeCount);
        });

        var finish = new Dictionary<Guid, DateTimeOffset>();
        var slots = new List<PlanSlot>();
        var warnings = new List<PlanWarning>();
        var failed = new HashSet<Guid>();

        // Задачи, полностью покрытые закреплёнными слотами, уже «запланированы».
        foreach (var item in items.Values.Where(i => i.RemainingMin == 0))
            finish[item.Task.Id] = fixedFuture.Where(s => s.TaskId == item.Task.Id).Select(s => s.EndAt)
                .DefaultIfEmpty(start).Max();

        // Незакрытые предшественники, которые нужно дождаться (вне снимка и выполненные не мешают).
        IEnumerable<Guid> OpenPredecessors(Guid id) =>
            input.Dependencies.PredecessorsOf(id).Where(p => tasks.ContainsKey(p) && !input.CompletedTaskIds.Contains(p));

        var pending = items.Keys.Where(id => !finish.ContainsKey(id)).ToHashSet();

        // 3. Основной цикл.
        while (pending.Count > 0)
        {
            // Задачи, чьи предшественники провалились, тоже проваливаются.
            foreach (var id in pending.Where(id => OpenPredecessors(id).Any(failed.Contains)).ToList())
            {
                var blocker = OpenPredecessors(id).First(failed.Contains);
                warnings.Add(new PlanWarning(id, PlanWarningKind.BlockedByUnscheduled,
                    $"«{tasks[id].Title}» не запланирована: ждёт «{tasks[blocker].Title}», для которой не нашлось времени."));
                failed.Add(id);
                pending.Remove(id);
            }

            var ready = pending.Where(id => OpenPredecessors(id).All(finish.ContainsKey)).ToList();
            if (ready.Count == 0)
            {
                // Остались только задачи в цикле зависимостей — в нормальной БД невозможно (циклы запрещены).
                foreach (var id in pending)
                    warnings.Add(new PlanWarning(id, PlanWarningKind.BlockedByUnscheduled,
                        $"«{tasks[id].Title}» не запланирована: циклическая зависимость."));
                break;
            }

            ready.Sort((a, b) => strategy.Compare(items[a], items[b], input.Now));
            var nextId = ready[0];
            var item = items[nextId];
            pending.Remove(nextId);

            var earliest = OpenPredecessors(nextId).Select(p => finish[p]).Append(start).Max();
            var allocation = Allocate(free, earliest, item.RemainingMin, settings.MinChunkMin);
            if (allocation == null)
            {
                warnings.Add(new PlanWarning(nextId, PlanWarningKind.NoTime,
                    $"«{item.Task.Title}» не помещается в рабочее время ближайших {settings.HorizonDays} дн. " +
                    $"(нужно {item.RemainingMin} мин)."));
                failed.Add(nextId);
                continue;
            }

            free = IntervalMath.Subtract(free, allocation);
            slots.AddRange(allocation.Select(a => new PlanSlot
            {
                TaskId = nextId, StartAt = a.Start, EndAt = a.End, IsFixed = false
            }));
            var fixedEnd = fixedFuture.Where(s => s.TaskId == nextId).Select(s => s.EndAt);
            finish[nextId] = allocation.Select(a => a.End).Concat(fixedEnd).Max();
        }

        // 4. Сроки.
        foreach (var t in tasks.Values.Where(t => t.DueAt.HasValue))
        {
            var due = t.DueAt!.Value;
            if (due < input.Now)
                warnings.Add(new PlanWarning(t.Id, PlanWarningKind.Overdue,
                    $"Срок «{t.Title}» уже прошёл ({Local(due, input.TimeZone):dd.MM HH:mm})."));
            else if (finish.TryGetValue(t.Id, out var f) && f > due)
                warnings.Add(new PlanWarning(t.Id, PlanWarningKind.MissesDeadline,
                    $"«{t.Title}» не успевает к сроку: по плану до {Local(f, input.TimeZone):dd.MM HH:mm}, " +
                    $"срок {Local(due, input.TimeZone):dd.MM HH:mm}."));
        }

        return new PlanResult(
            slots.OrderBy(s => s.StartAt).ToList(),
            finish,
            warnings.OrderBy(w => w.Kind).ThenBy(w => w.Message).ToList(),
            settings.Strategy);
    }

    /// <summary>
    /// Подбирает куски свободного времени начиная с <paramref name="earliest"/> суммарно на <paramref name="minutes"/>.
    /// Кусок не короче <paramref name="minChunk"/> (кроме случая, когда осталось меньше). Null — не помещается.
    /// </summary>
    internal static List<TimeInterval>? Allocate(IReadOnlyList<TimeInterval> free, DateTimeOffset earliest, int minutes, int minChunk)
    {
        if (minutes <= 0)
            return [];

        var result = new List<TimeInterval>();
        var remaining = TimeSpan.FromMinutes(minutes);
        foreach (var f in free)
        {
            if (f.End <= earliest) continue;
            var s = f.Start < earliest ? RoundUp(earliest) : f.Start;
            if (s >= f.End) continue;

            var available = f.End - s;
            var needed = remaining;
            // Кусок короче минимального не берём, если только это не весь остаток задачи.
            if (available < needed && available < TimeSpan.FromMinutes(minChunk))
                continue;

            var take = available < needed ? available : needed;
            // Не оставлять «хвост» короче минимального куска: лучше взять меньше сейчас.
            var rest = needed - take;
            if (rest > TimeSpan.Zero && rest < TimeSpan.FromMinutes(minChunk))
            {
                take = needed - TimeSpan.FromMinutes(minChunk);
                if (take < TimeSpan.FromMinutes(minChunk))
                    continue;
            }

            result.Add(new TimeInterval(s, s + take));
            remaining -= take;
            if (remaining <= TimeSpan.Zero)
                return result;
        }
        return null;
    }

    internal static DateTimeOffset RoundUp(DateTimeOffset t)
    {
        var ticks = TimeSpan.FromMinutes(GridMinutes).Ticks;
        var trimmed = new DateTimeOffset(t.Ticks - t.Ticks % ticks, t.Offset);
        return trimmed == t ? t : trimmed.AddTicks(ticks);
    }

    private static DateTimeOffset Local(DateTimeOffset t, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(t, zone);
}
