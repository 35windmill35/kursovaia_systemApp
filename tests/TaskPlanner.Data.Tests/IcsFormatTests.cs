using TaskPlanner.Core.Planning;
using TaskPlanner.Data.Calendar;
using Xunit;

namespace TaskPlanner.Data.Tests;

public class IcsFormatTests
{
    private static readonly TimeZoneInfo Msk = TimeZoneInfo.CreateCustomTimeZone("Test/MSK", TimeSpan.FromHours(3), "MSK", "MSK");
    private static DateTimeOffset At(int month, int day, int hour, int minute = 0) =>
        new(month == 1 ? 2027 : 2026, month, day, hour, minute, 0, TimeSpan.FromHours(3));

    private const string Sample = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//test//RU
        BEGIN:VTIMEZONE
        TZID:Europe/Moscow
        BEGIN:STANDARD
        DTSTART:19700101T000000
        TZOFFSETFROM:+0300
        TZOFFSETTO:+0300
        END:STANDARD
        END:VTIMEZONE
        BEGIN:VEVENT
        UID:lecture-1
        SUMMARY:Пара по РиСПР
        DESCRIPTION:Ауд. 52-18
        DTSTART;TZID=Europe/Moscow:20261222T100000
        DTEND;TZID=Europe/Moscow:20261222T113000
        RRULE:FREQ=WEEKLY;COUNT=3
        END:VEVENT
        BEGIN:VEVENT
        UID:meeting-1
        SUMMARY:Встреча с руководителем
        DTSTART:20261223T120000Z
        DTEND:20261223T130000Z
        END:VEVENT
        BEGIN:VEVENT
        UID:cancelled-1
        STATUS:CANCELLED
        SUMMARY:Отменено
        DTSTART:20261224T120000Z
        DTEND:20261224T130000Z
        END:VEVENT
        BEGIN:VEVENT
        UID:holiday
        SUMMARY:Выходной
        DTSTART;VALUE=DATE:20261231
        DTEND;VALUE=DATE:20270101
        END:VEVENT
        END:VCALENDAR
        """;

    [Fact]
    public void Parse_ExpandsRecurrence_UsesTimeZones_SkipsCancelled()
    {
        var events = IcsFormat.Parse(Sample, At(12, 20, 0), At(1, 31, 0), Msk).OrderBy(e => e.Start).ToList();

        var lectures = events.Where(e => e.Title == "Пара по РиСПР").ToList();
        Assert.Equal(3, lectures.Count);
        Assert.Equal(At(12, 22, 10), lectures[0].Start);
        Assert.Equal(At(12, 22, 11, 30), lectures[0].End);
        Assert.Equal(At(12, 29, 10), lectures[1].Start);
        Assert.Equal(3, lectures.Select(l => l.ExternalId).Distinct().Count());   // у каждого экземпляра свой id
        Assert.StartsWith("lecture-1/", lectures[0].ExternalId);
        Assert.Equal("Ауд. 52-18", lectures[0].Description);

        var meeting = events.Single(e => e.Title == "Встреча с руководителем");
        Assert.Equal("meeting-1", meeting.ExternalId);
        Assert.Equal(At(12, 23, 15), meeting.Start);

        Assert.DoesNotContain(events, e => e.Title == "Отменено");
    }

    [Fact]
    public void Parse_AllDay_StartsAtLocalMidnight()
    {
        var holiday = IcsFormat.Parse(Sample, At(12, 20, 0), At(1, 31, 0), Msk).Single(e => e.Title == "Выходной");

        Assert.True(holiday.AllDay);
        Assert.Equal(At(12, 31, 0), holiday.Start);
        Assert.Equal(At(1, 1, 0), holiday.End);
    }

    [Fact]
    public void Parse_RespectsWindow()
    {
        var events = IcsFormat.Parse(Sample, At(12, 28, 0), At(12, 30, 0), Msk);

        Assert.Equal(At(12, 29, 10), Assert.Single(events).Start);
    }

    [Fact]
    public void Parse_Garbage_ThrowsFormatException()
    {
        Assert.Throws<FormatException>(() => IcsFormat.Parse("это не календарь", At(12, 1, 0), At(12, 31, 0), Msk));
    }

    [Fact]
    public void ExportPlan_RoundTrips()
    {
        var entries = new[]
        {
            new AgendaEntry(At(12, 21, 9), At(12, 21, 10, 30), "Модель БД", AgendaKind.Task, Guid.NewGuid(), Guid.NewGuid(), IsFixed: true),
            new AgendaEntry(At(12, 21, 11), At(12, 21, 12), "Пара", AgendaKind.Busy)   // занятое время не экспортируется
        };

        var ics = IcsFormat.ExportPlan(entries);
        var back = IcsFormat.Parse(ics, At(12, 20, 0), At(12, 23, 0), Msk);

        var e = Assert.Single(back);
        Assert.Equal("Модель БД", e.Title);
        Assert.Equal(At(12, 21, 9), e.Start);
        Assert.Equal(At(12, 21, 10, 30), e.End);
    }
}
