using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Planning;
using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public class IntervalAndScheduleTests
{
    internal static readonly TimeZoneInfo Msk =
        TimeZoneInfo.CreateCustomTimeZone("Test/MSK", TimeSpan.FromHours(3), "MSK", "MSK");

    internal static DateTimeOffset At(int day, int hour, int minute = 0) =>
        new(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(3));

    [Fact]
    public void Subtract_HandlesOverlapsAndEdges()
    {
        var free = new[] { new TimeInterval(At(21, 9), At(21, 18)) };
        var busy = new[]
        {
            new TimeInterval(At(21, 8), At(21, 10)),     // захватывает начало
            new TimeInterval(At(21, 12), At(21, 13)),
            new TimeInterval(At(21, 12, 30), At(21, 14)), // пересекается с предыдущим
            new TimeInterval(At(21, 17), At(21, 19))      // захватывает конец
        };

        var result = IntervalMath.Subtract(free, busy);

        Assert.Equal(new[]
        {
            new TimeInterval(At(21, 10), At(21, 12)),
            new TimeInterval(At(21, 14), At(21, 17))
        }, result.ToArray());
    }

    [Fact]
    public void WorkingIntervals_SkipWeekend_SplitByBreak_ClipToWindow()
    {
        // 19.12.2026 — суббота, 21.12 — понедельник.
        var result = WorkSchedule.Default.WorkingIntervals(At(19, 12), At(21, 15), Msk);

        Assert.Equal(new[]
        {
            new TimeInterval(At(21, 9), At(21, 13)),
            new TimeInterval(At(21, 14), At(21, 15))
        }, result.ToArray());
    }

    [Fact]
    public void Clip_DropsIntervalsOutsideWindow()
    {
        var intervals = new[]
        {
            new TimeInterval(At(21, 9), At(21, 13)),
            new TimeInterval(At(21, 14), At(21, 18))   // целиком после окна
        };

        var result = IntervalMath.Clip(intervals, At(21, 10), At(21, 12));

        Assert.Equal(new[] { new TimeInterval(At(21, 10), At(21, 12)) }, result.ToArray());
    }

    [Fact]
    public void Validate_RejectsBadSchedule()
    {
        var bad = new WorkSchedule
        {
            Days = { [DayOfWeek.Monday] = new WorkDay(new TimeOnly(18, 0), new TimeOnly(9, 0)) }
        };
        Assert.NotNull(bad.Validate());

        var badBreak = new WorkSchedule
        {
            Days = { [DayOfWeek.Monday] = new WorkDay(new TimeOnly(9, 0), new TimeOnly(18, 0), new TimeOnly(19, 0), new TimeOnly(20, 0)) }
        };
        Assert.NotNull(badBreak.Validate());
        Assert.Null(WorkSchedule.Default.Validate());
        Assert.Null(new PlannerSettings().Validate());
    }
}

public class SchedulerTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => IntervalAndScheduleTests.At(day, hour, minute);

    /// <summary>Понедельник 21.12.2026, 09:00 МСК.</summary>
    private static readonly DateTimeOffset Monday9 = At(21, 9);

    /// <summary>Простой график для наглядных тестов: будни 09:00–13:00 без перерыва.</summary>
    private static PlannerSettings Settings(PlanningStrategyKind strategy = PlanningStrategyKind.EarliestDeadline) => new()
    {
        Strategy = strategy,
        HorizonDays = 7,
        MinChunkMin = 30,
        Schedule = new WorkSchedule
        {
            Days = DayNames.Week.Take(5).ToDictionary(d => d, _ => new WorkDay(new TimeOnly(9, 0), new TimeOnly(13, 0)))
        }
    };

    private static TaskItem T(string title, int? estimate = 60, DateTimeOffset? due = null,
        TaskPriority priority = TaskPriority.Normal, int postponed = 0) => new()
    {
        Title = title, EstimateMin = estimate, DueAt = due, Priority = priority,
        PostponeCount = postponed, CreatedAt = Monday9.AddDays(-1)
    };

    private static PlanResult Plan(IEnumerable<TaskItem> tasks, PlannerSettings? settings = null,
        IEnumerable<(TaskItem, TaskItem)>? deps = null, IEnumerable<TimeInterval>? busy = null,
        IEnumerable<PlanSlot>? fixedSlots = null, DateTimeOffset? now = null) =>
        Scheduler.Build(new PlanningInput
        {
            Now = now ?? Monday9,
            TimeZone = IntervalAndScheduleTests.Msk,
            Settings = settings ?? Settings(),
            Tasks = tasks.ToList(),
            Dependencies = new DependencyGraph((deps ?? []).Select(d => (d.Item1.Id, d.Item2.Id))),
            Busy = (busy ?? []).ToList(),
            FixedSlots = (fixedSlots ?? []).ToList()
        });

    private static string[] Order(PlanResult r, params TaskItem[] tasks) =>
        r.Slots.Select(s => tasks.Single(t => t.Id == s.TaskId).Title).Distinct().ToArray();

    [Fact]
    public void Edf_OrdersByDeadline_NoDeadlineLast()
    {
        var a = T("A", due: At(25, 12));
        var b = T("B", due: At(22, 12));
        var c = T("C");

        var r = Plan([a, b, c]);

        Assert.Equal(new[] { "B", "A", "C" }, Order(r, a, b, c));
        Assert.Equal(Monday9, r.Slots[0].StartAt);
        Assert.Equal(At(21, 10), r.Slots[0].EndAt);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void Priority_OrdersByPriorityThenDeadline()
    {
        var low = T("Низкий", due: At(21, 12), priority: TaskPriority.Low);
        var high = T("Высокий", due: At(25, 12), priority: TaskPriority.High);
        var crit = T("Критический", priority: TaskPriority.Critical);

        var r = Plan([low, high, crit], Settings(PlanningStrategyKind.Priority));

        Assert.Equal(new[] { "Критический", "Высокий", "Низкий" }, Order(r, low, high, crit));
    }

    [Fact]
    public void ValueDensity_ShortImportantFirst()
    {
        var longImportant = T("Длинная важная", 180, priority: TaskPriority.High);       // 3 / 3 ч = 1
        var shortNormal = T("Короткая обычная", 30, priority: TaskPriority.Normal);      // 2 / 0,5 ч = 4
        var shortHigh = T("Короткая важная", 30, priority: TaskPriority.High);           // 3 / 0,5 ч = 6

        var r = Plan([longImportant, shortNormal, shortHigh], Settings(PlanningStrategyKind.ValueDensity));

        Assert.Equal(new[] { "Короткая важная", "Короткая обычная", "Длинная важная" },
            Order(r, longImportant, shortNormal, shortHigh));
    }

    [Fact]
    public void Eisenhower_QuadrantsInOrder()
    {
        var urgentImportant = T("Срочно+важно", due: At(22, 12), priority: TaskPriority.High);
        var important = T("Важно", due: At(30, 12), priority: TaskPriority.Critical);
        var urgent = T("Срочно", due: At(21, 12), priority: TaskPriority.Low);
        var other = T("Прочее", priority: TaskPriority.Normal);

        var settings = Settings(PlanningStrategyKind.Eisenhower) with { HorizonDays = 10 };
        var r = Plan([other, urgent, important, urgentImportant], settings);

        Assert.Equal(new[] { "Срочно+важно", "Важно", "Срочно", "Прочее" },
            Order(r, other, urgent, important, urgentImportant));
    }

    [Fact]
    public void Dependencies_SuccessorAfterAllPredecessors_EvenIfMoreImportant()
    {
        var design = T("Проект", 60, priority: TaskPriority.Low);
        var spec = T("ТЗ", 90, priority: TaskPriority.Low);
        var code = T("Код", 60, priority: TaskPriority.Critical);

        var r = Plan([code, design, spec], Settings(PlanningStrategyKind.Priority),
            deps: [(design, code), (spec, code)]);

        var codeSlot = r.Slots.Single(s => s.TaskId == code.Id);
        Assert.True(codeSlot.StartAt >= r.Finish[design.Id]);
        Assert.True(codeSlot.StartAt >= r.Finish[spec.Id]);
        Assert.Equal(At(21, 11, 30), codeSlot.StartAt);
    }

    [Fact]
    public void Dependencies_OnTaskOutsideSnapshot_AreIgnored()
    {
        var done = T("Уже сделано");                       // в снимок не входит — выполнена
        var next = T("Следующая");

        var r = Plan([next], deps: [(done, next)]);

        Assert.Equal(Monday9, r.Slots.Single().StartAt);
    }

    [Fact]
    public void BusyEvents_AreSkipped()
    {
        var a = T("A", 120);

        var r = Plan([a], busy: [new TimeInterval(At(21, 9, 30), At(21, 10, 30))]);

        // До события только 30 минут — это ровно минимальный кусок, потом продолжение после события.
        Assert.Equal(new[]
        {
            (At(21, 9), At(21, 9, 30)),
            (At(21, 10, 30), At(21, 12))
        }, r.Slots.Select(s => (s.StartAt, s.EndAt)).ToArray());
    }

    [Fact]
    public void ShortGap_SmallerThanMinChunk_IsNotUsedForPartOfTask()
    {
        var a = T("A", 60);

        // Свободно только 09:00–09:20 до события — меньше минимального куска (30 мин).
        var r = Plan([a], busy: [new TimeInterval(At(21, 9, 20), At(21, 10))]);

        Assert.Equal(At(21, 10), r.Slots.Single().StartAt);
    }

    [Fact]
    public void ShortTask_FitsIntoShortGap()
    {
        var quick = T("Звонок", 15);

        var r = Plan([quick], busy: [new TimeInterval(At(21, 9, 20), At(21, 10))]);

        Assert.Equal((At(21, 9), At(21, 9, 15)), (r.Slots.Single().StartAt, r.Slots.Single().EndAt));
    }

    [Fact]
    public void FixedSlots_OccupyTime_AndReduceRemainingWork()
    {
        var a = T("A", 90);
        var b = T("B", 60, due: At(21, 12));
        var pinned = new PlanSlot { TaskId = a.Id, StartAt = At(21, 9), EndAt = At(21, 10), IsFixed = true };

        var r = Plan([a, b], fixedSlots: [pinned]);

        Assert.Equal(At(21, 10), r.Slots.Single(s => s.TaskId == b.Id).StartAt);
        var aSlot = r.Slots.Single(s => s.TaskId == a.Id);
        Assert.Equal(30, (aSlot.EndAt - aSlot.StartAt).TotalMinutes); // 90 − 60 закреплено
        Assert.All(r.Slots, s => Assert.False(s.IsFixed));
    }

    [Fact]
    public void TaskFullyCoveredByFixedSlots_GetsNoNewSlots()
    {
        var a = T("A", 60);
        var pinned = new PlanSlot { TaskId = a.Id, StartAt = At(21, 11), EndAt = At(21, 12), IsFixed = true };

        var r = Plan([a], fixedSlots: [pinned]);

        Assert.Empty(r.Slots);
        Assert.Equal(At(21, 12), r.Finish[a.Id]);
    }

    [Fact]
    public void LongTask_IsSplitAcrossDays()
    {
        var big = T("Большая", 360);   // 6 часов при 4-часовом рабочем дне

        var r = Plan([big]);

        Assert.Equal(2, r.Slots.Count);
        Assert.Equal((At(21, 9), At(21, 13)), (r.Slots[0].StartAt, r.Slots[0].EndAt));
        Assert.Equal((At(22, 9), At(22, 11)), (r.Slots[1].StartAt, r.Slots[1].EndAt));
    }

    [Fact]
    public void MissedDeadline_ProducesWarning()
    {
        var a = T("Отчёт", 180, due: At(21, 11));

        var r = Plan([a]);

        var w = Assert.Single(r.Warnings);
        Assert.Equal(PlanWarningKind.MissesDeadline, w.Kind);
        Assert.Contains("21.12 12:00", w.Message);   // плановое окончание
        Assert.True(r.IsScheduled(a.Id));            // план всё равно построен
    }

    [Fact]
    public void Overdue_ProducesWarning()
    {
        var a = T("Просрочено", due: At(20, 18));

        var r = Plan([a]);

        Assert.Equal(PlanWarningKind.Overdue, Assert.Single(r.Warnings).Kind);
    }

    [Fact]
    public void NoTime_PropagatesToSuccessors()
    {
        var huge = T("Огромная", 60 * 40);   // 40 ч при 20 рабочих часах в горизонте
        var after = T("После огромной", 30);
        var independent = T("Независимая", 30);

        var r = Plan([huge, after, independent], deps: [(huge, after)]);

        Assert.Contains(r.Warnings, w => w.TaskId == huge.Id && w.Kind == PlanWarningKind.NoTime);
        Assert.Contains(r.Warnings, w => w.TaskId == after.Id && w.Kind == PlanWarningKind.BlockedByUnscheduled);
        Assert.False(r.IsScheduled(huge.Id));
        Assert.DoesNotContain(r.Slots, s => s.TaskId == huge.Id); // частичного плана не остаётся
        Assert.True(r.IsScheduled(independent.Id));
    }

    [Fact]
    public void Aging_RaisesPostponedTask()
    {
        var fresh = T("Новая", priority: TaskPriority.High, due: At(23, 12));
        var postponed = T("Откладывали", priority: TaskPriority.Normal, due: At(24, 12), postponed: 3); // 2 + 1,5 = 3,5

        var r = Plan([fresh, postponed], Settings(PlanningStrategyKind.Priority));

        Assert.Equal(new[] { "Откладывали", "Новая" }, Order(r, fresh, postponed));
    }

    [Fact]
    public void DefaultEstimate_UsedWhenMissing()
    {
        var a = T("Без оценки", estimate: null);

        var r = Plan([a], Settings() with { DefaultEstimateMin = 45 });

        Assert.Equal(45, (r.Slots.Single().EndAt - r.Slots.Single().StartAt).TotalMinutes);
    }

    [Fact]
    public void Now_IsRoundedUpToGrid_AndPastTimeIsNotUsed()
    {
        var a = T("A", 30);

        var r = Plan([a], now: At(21, 10, 2));

        Assert.Equal(At(21, 10, 5), r.Slots.Single().StartAt);
    }

    [Fact]
    public void ClosedTasks_AreIgnored()
    {
        var done = T("Сделано");
        done.Status = TaskItemStatus.Done;

        Assert.Empty(Plan([done]).Slots);
    }
}
