using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public class QuickAddParserTests
{
    // Понедельник, 21 декабря 2026, 15:00
    private static readonly DateTime Now = new(2026, 12, 21, 15, 0, 0);

    [Fact]
    public void PlainTitle_NothingElse()
    {
        var r = QuickAddParser.Parse("  Купить   молоко ", Now);
        Assert.Equal("Купить молоко", r.Title);
        Assert.Null(r.DueLocal);
        Assert.Null(r.Priority);
        Assert.Null(r.CategoryName);
        Assert.Null(r.EstimateMin);
        Assert.True(r.IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("завтра !! #учёба")]
    public void EmptyTitle_IsInvalid(string? text)
    {
        Assert.False(QuickAddParser.Parse(text, Now).IsValid);
    }

    [Fact]
    public void AllParts_Recognized()
    {
        var r = QuickAddParser.Parse("Отчёт о курсовой работе завтра в 18 !! #учёба ~1,5ч", Now);
        Assert.Equal("Отчёт о курсовой работе", r.Title);
        Assert.Equal(new DateTime(2026, 12, 22, 18, 0, 0), r.DueLocal);
        Assert.Equal(TaskPriority.Critical, r.Priority);
        Assert.Equal("учёба", r.CategoryName);
        Assert.Equal(90, r.EstimateMin);
    }

    [Theory]
    [InlineData("сегодня", 2026, 12, 21)]
    [InlineData("Завтра,", 2026, 12, 22)]
    [InlineData("послезавтра", 2026, 12, 23)]
    [InlineData("пт", 2026, 12, 25)]
    [InlineData("в пятницу", 2026, 12, 25)]
    [InlineData("до среды", 2026, 12, 23)]
    [InlineData("пн", 2026, 12, 28)] // сегодня понедельник — значит, следующий
    [InlineData("до 30.12", 2026, 12, 30)]
    [InlineData("05.01", 2027, 1, 5)] // дата уже прошла в этом году
    [InlineData("10.02.2027", 2027, 2, 10)]
    public void Date_WithoutTime_IsEndOfDay(string part, int y, int m, int d)
    {
        var r = QuickAddParser.Parse("Сдать лабу " + part, Now);
        Assert.Equal("Сдать лабу", r.Title);
        Assert.Equal(new DateTime(y, m, d, 23, 59, 0), r.DueLocal);
    }

    [Fact]
    public void TimeOnly_LaterToday()
    {
        var r = QuickAddParser.Parse("Позвонить в 17:30", Now);
        Assert.Equal("Позвонить", r.Title);
        Assert.Equal(new DateTime(2026, 12, 21, 17, 30, 0), r.DueLocal);
    }

    [Fact]
    public void TimeOnly_AlreadyPassed_MovesToTomorrow()
    {
        var r = QuickAddParser.Parse("Пробежка 9:00", Now);
        Assert.Equal(new DateTime(2026, 12, 22, 9, 0, 0), r.DueLocal);
    }

    [Fact]
    public void BareNumber_AfterPreposition_IsHour_ButNotOtherwise()
    {
        Assert.Equal(new DateTime(2026, 12, 21, 18, 0, 0), QuickAddParser.Parse("Встреча в 18", Now).DueLocal);

        var r = QuickAddParser.Parse("Прочитать 3 главы", Now);
        Assert.Equal("Прочитать 3 главы", r.Title);
        Assert.Null(r.DueLocal);
    }

    [Fact]
    public void Preposition_WithoutDate_StaysInTitle()
    {
        var r = QuickAddParser.Parse("Сходить в магазин", Now);
        Assert.Equal("Сходить в магазин", r.Title);
        Assert.Null(r.DueLocal);
    }

    [Theory]
    [InlineData("!", TaskPriority.High)]
    [InlineData("!!", TaskPriority.Critical)]
    [InlineData("!!!", TaskPriority.Critical)]
    [InlineData("!низкий", TaskPriority.Low)]
    [InlineData("!срочно", TaskPriority.Critical)]
    public void Priority(string mark, TaskPriority expected)
    {
        var r = QuickAddParser.Parse("Задача " + mark, Now);
        Assert.Equal("Задача", r.Title);
        Assert.Equal(expected, r.Priority);
    }

    [Theory]
    [InlineData("~30", 30)]
    [InlineData("~45м", 45)]
    [InlineData("~20мин", 20)]
    [InlineData("~1ч", 60)]
    [InlineData("~1.5ч", 90)]
    [InlineData("~2ч30м", 150)]
    public void Estimate(string mark, int minutes)
    {
        var r = QuickAddParser.Parse("Задача " + mark, Now);
        Assert.Equal("Задача", r.Title);
        Assert.Equal(minutes, r.EstimateMin);
    }

    [Theory]
    [InlineData("~")]
    [InlineData("~много")]
    [InlineData("~0")]
    public void BadEstimate_StaysInTitle(string mark)
    {
        var r = QuickAddParser.Parse("Задача " + mark, Now);
        Assert.Null(r.EstimateMin);
        Assert.Equal("Задача " + mark, r.Title);
    }

    [Fact]
    public void Category_UnderscoreIsSpace_OnlyFirstTaken()
    {
        var r = QuickAddParser.Parse("Убраться #дом_и_быт #работа", Now);
        Assert.Equal("дом и быт", r.CategoryName);
        Assert.Equal("Убраться #работа", r.Title);
    }

    [Fact]
    public void SecondDate_StaysInTitle()
    {
        var r = QuickAddParser.Parse("Перенести с завтра на пятницу", Now);
        // срок берётся по первой дате, вторая остаётся в названии
        Assert.Equal(new DateTime(2026, 12, 22, 23, 59, 0), r.DueLocal);
        Assert.Equal("Перенести с на пятницу", r.Title);
    }

    [Fact]
    public void InvalidDate_StaysInTitle()
    {
        var r = QuickAddParser.Parse("Версия 31.02", Now);
        Assert.Null(r.DueLocal);
        Assert.Equal("Версия 31.02", r.Title);
    }

    [Fact]
    public void ToDraft_UsesZoneOffset()
    {
        var msk = TimeZoneInfo.CreateCustomTimeZone("MSK", TimeSpan.FromHours(3), "MSK", "MSK");
        var r = QuickAddParser.Parse("Отчёт завтра 18:00 !", Now);
        var draft = r.ToDraft(categoryId: null, msk);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.FromHours(3)), draft.DueAt);
        Assert.Equal(TaskPriority.High, draft.Priority);
        Assert.Equal("Отчёт", draft.Title);
    }
}

public class DeadlineRemindersTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 15, 0, 0, TimeSpan.FromHours(3));
    private static readonly TimeSpan Lead = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private static TaskItem Task(string title, DateTimeOffset? due, TaskItemStatus status = TaskItemStatus.New) =>
        new() { Title = title, DueAt = due, Status = status };

    [Fact]
    public void Selects_Soon_And_RecentOverdue_Only()
    {
        var tasks = new[]
        {
            Task("скоро", Now.AddMinutes(10)),
            Task("не скоро", Now.AddMinutes(40)),
            Task("только что", Now.AddMinutes(-5)),
            Task("давно", Now.AddHours(-3)),
            Task("без срока", null),
            Task("сделана", Now.AddMinutes(5), TaskItemStatus.Done),
            Task("в архиве", Now.AddMinutes(-5), TaskItemStatus.Archived)
        };

        var result = DeadlineReminders.Select(tasks, Now, Lead, Window, new HashSet<string>());

        Assert.Equal(["только что", "скоро"], result.Select(r => r.Title));
        Assert.Equal(ReminderKind.Overdue, result[0].Kind);
        Assert.Equal(ReminderKind.Soon, result[1].Kind);
        Assert.Equal(1, DeadlineReminders.CountLongOverdue(tasks, Now, Window));
    }

    [Fact]
    public void AlreadyShown_NotRepeated_ButMovedDeadlineIsNew()
    {
        var task = Task("отчёт", Now.AddMinutes(10));
        var first = DeadlineReminders.Select([task], Now, Lead, Window, new HashSet<string>());
        var shown = first.Select(r => r.Key).ToHashSet();

        Assert.Empty(DeadlineReminders.Select([task], Now.AddMinutes(1), Lead, Window, shown));

        // срок прошёл — это уже другое напоминание
        var overdue = DeadlineReminders.Select([task], Now.AddMinutes(11), Lead, Window, shown);
        Assert.Equal(ReminderKind.Overdue, Assert.Single(overdue).Kind);

        // срок перенесли — снова «скоро»
        task.DueAt = Now.AddMinutes(12);
        Assert.Single(DeadlineReminders.Select([task], Now, Lead, Window, shown));
    }

    [Fact]
    public void ZeroLead_OnlyOverdue()
    {
        var tasks = new[] { Task("скоро", Now.AddMinutes(1)), Task("прошёл", Now) };
        var result = DeadlineReminders.Select(tasks, Now, TimeSpan.Zero, Window, new HashSet<string>());
        Assert.Equal("прошёл", Assert.Single(result).Title);
    }

    [Fact]
    public void Format_Texts()
    {
        var soon = new DeadlineReminder(Guid.NewGuid(), "Отчёт", Now.AddMinutes(14).AddSeconds(30), ReminderKind.Soon);
        Assert.Equal(("Срок через 15 мин", "Отчёт"), DeadlineReminders.Format(soon, Now));

        var far = soon with { DueAt = Now.AddMinutes(75) };
        Assert.Equal("Срок через 1 ч 15 мин", DeadlineReminders.Format(far, Now).Title);

        var over = soon with { Kind = ReminderKind.Overdue };
        Assert.Equal("Срок истёк", DeadlineReminders.Format(over, Now).Title);
    }
}
