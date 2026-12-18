using System.Globalization;

namespace TaskPlanner.Core.Services;

public enum RecurrenceFrequency
{
    Daily,
    Weekly,
    Monthly
}

/// <summary>
/// Разбор и расчёт правила повторения — подмножество RRULE из RFC 5545:
/// <c>FREQ=DAILY|WEEKLY|MONTHLY</c> и необязательный <c>INTERVAL=n</c>.
/// Формат совместим с iCalendar, что пригодится при импорте/экспорте .ics.
/// </summary>
public readonly record struct Recurrence(RecurrenceFrequency Frequency, int Interval = 1)
{
    public static bool TryParse(string? rule, out Recurrence recurrence)
    {
        recurrence = default;
        if (string.IsNullOrWhiteSpace(rule))
            return false;

        RecurrenceFrequency? freq = null;
        var interval = 1;

        foreach (var part in rule.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv.Length != 2)
                return false;

            switch (kv[0].ToUpperInvariant())
            {
                case "FREQ":
                    freq = kv[1].ToUpperInvariant() switch
                    {
                        "DAILY" => RecurrenceFrequency.Daily,
                        "WEEKLY" => RecurrenceFrequency.Weekly,
                        "MONTHLY" => RecurrenceFrequency.Monthly,
                        _ => null
                    };
                    if (freq == null)
                        return false;
                    break;
                case "INTERVAL":
                    if (!int.TryParse(kv[1], NumberStyles.None, CultureInfo.InvariantCulture, out interval) || interval < 1)
                        return false;
                    break;
                default:
                    return false; // неподдерживаемые части правила не принимаем молча
            }
        }

        if (freq == null)
            return false;

        recurrence = new Recurrence(freq.Value, interval);
        return true;
    }

    public static Recurrence Parse(string rule) =>
        TryParse(rule, out var r) ? r : throw new FormatException($"Неверное правило повторения: «{rule}».");

    /// <summary>Следующее наступление после <paramref name="from"/>.</summary>
    public DateTimeOffset Next(DateTimeOffset from) => Frequency switch
    {
        RecurrenceFrequency.Daily => from.AddDays(Interval),
        RecurrenceFrequency.Weekly => from.AddDays(7 * Interval),
        RecurrenceFrequency.Monthly => from.AddMonths(Interval),
        _ => throw new ArgumentOutOfRangeException()
    };

    public override string ToString() =>
        Interval == 1 ? $"FREQ={Frequency.ToString().ToUpperInvariant()}"
                      : $"FREQ={Frequency.ToString().ToUpperInvariant()};INTERVAL={Interval}";
}
