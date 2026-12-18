using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public class RecurrenceTests
{
    [Theory]
    [InlineData("FREQ=DAILY", RecurrenceFrequency.Daily, 1)]
    [InlineData("freq=weekly;interval=2", RecurrenceFrequency.Weekly, 2)]
    [InlineData(" FREQ = MONTHLY ; INTERVAL = 3 ", RecurrenceFrequency.Monthly, 3)]
    public void TryParse_Valid(string rule, RecurrenceFrequency freq, int interval)
    {
        Assert.True(Recurrence.TryParse(rule, out var r));
        Assert.Equal(freq, r.Frequency);
        Assert.Equal(interval, r.Interval);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("FREQ=YEARLY")]
    [InlineData("INTERVAL=2")]
    [InlineData("FREQ=DAILY;INTERVAL=0")]
    [InlineData("FREQ=DAILY;BYDAY=MO")]
    [InlineData("мусор")]
    public void TryParse_Invalid(string? rule)
    {
        Assert.False(Recurrence.TryParse(rule, out _));
    }

    [Fact]
    public void Next_Monthly_HandlesMonthEnd()
    {
        var r = Recurrence.Parse("FREQ=MONTHLY");
        var jan31 = new DateTimeOffset(2027, 1, 31, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateTimeOffset(2027, 2, 28, 10, 0, 0, TimeSpan.Zero), r.Next(jan31));
    }

    [Fact]
    public void ToString_IsNormalized()
    {
        Assert.Equal("FREQ=WEEKLY", Recurrence.Parse("freq=weekly;interval=1").ToString());
        Assert.Equal("FREQ=DAILY;INTERVAL=2", Recurrence.Parse("FREQ=DAILY;INTERVAL=2").ToString());
    }
}
