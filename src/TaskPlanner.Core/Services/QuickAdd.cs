using System.Globalization;
using System.Text.RegularExpressions;
using TaskPlanner.Core.Entities;

namespace TaskPlanner.Core.Services;

/// <summary>Результат разбора строки быстрого добавления.</summary>
/// <param name="Title">Название — всё, что не распознано как срок, приоритет, категория или оценка.</param>
/// <param name="DueLocal">Срок в местном времени пользователя.</param>
public sealed record QuickAddResult(
    string Title,
    DateTime? DueLocal,
    TaskPriority? Priority,
    string? CategoryName,
    int? EstimateMin)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Title);

    public TaskDraft ToDraft(Guid? categoryId, TimeZoneInfo zone) => new()
    {
        Title = Title,
        DueAt = DueLocal is { } d
            ? new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Unspecified), zone.GetUtcOffset(d))
            : null,
        Priority = Priority ?? TaskPriority.Normal,
        EstimateMin = EstimateMin,
        CategoryId = categoryId
    };
}

/// <summary>
/// Разбор строки окна быстрого добавления (ФТ-3, PLAN 1.16). Понимает:
/// <list type="bullet">
/// <item>срок: «сегодня», «завтра», «послезавтра», день недели («пт», «в пятницу»), дату «25.12» или «25.12.2026»;</item>
/// <item>время: «18:30», «в 18»; без даты — ближайшее такое время, без времени — 23:59;</item>
/// <item>приоритет: «!» — высокий, «!!» — критический, «!низкий» — низкий;</item>
/// <item>категорию: «#учёба» (подчёркивание — пробел: «#дом_и_быт»);</item>
/// <item>оценку: «~30», «~30м», «~1ч», «~1,5ч», «~1ч30м».</item>
/// </list>
/// Распознанные слова (и предлоги «в», «до», «к», «на» перед ними) из названия убираются.
/// </summary>
public static partial class QuickAddParser
{
    private static readonly HashSet<string> Prepositions = ["в", "во", "до", "к", "ко", "на"];

    private static readonly Dictionary<string, DayOfWeek> WeekDays = new()
    {
        ["пн"] = DayOfWeek.Monday, ["понедельник"] = DayOfWeek.Monday, ["понедельника"] = DayOfWeek.Monday,
        ["вт"] = DayOfWeek.Tuesday, ["вторник"] = DayOfWeek.Tuesday, ["вторника"] = DayOfWeek.Tuesday,
        ["ср"] = DayOfWeek.Wednesday, ["среда"] = DayOfWeek.Wednesday, ["среду"] = DayOfWeek.Wednesday, ["среды"] = DayOfWeek.Wednesday,
        ["чт"] = DayOfWeek.Thursday, ["четверг"] = DayOfWeek.Thursday, ["четверга"] = DayOfWeek.Thursday,
        ["пт"] = DayOfWeek.Friday, ["пятница"] = DayOfWeek.Friday, ["пятницу"] = DayOfWeek.Friday, ["пятницы"] = DayOfWeek.Friday,
        ["сб"] = DayOfWeek.Saturday, ["суббота"] = DayOfWeek.Saturday, ["субботу"] = DayOfWeek.Saturday, ["субботы"] = DayOfWeek.Saturday,
        ["вс"] = DayOfWeek.Sunday, ["воскресенье"] = DayOfWeek.Sunday, ["воскресенья"] = DayOfWeek.Sunday
    };

    public static QuickAddResult Parse(string? text, DateTime nowLocal)
    {
        var tokens = (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var used = new bool[tokens.Length];
        var today = DateOnly.FromDateTime(nowLocal);

        DateOnly? date = null;
        TimeOnly? time = null;
        TaskPriority? priority = null;
        string? category = null;
        int? estimate = null;

        for (var i = 0; i < tokens.Length; i++)
        {
            if (used[i])
                continue;
            var raw = tokens[i];
            var word = Normalize(raw);

            if (category == null && raw.StartsWith('#') && raw.Length > 1)
            {
                category = raw[1..].TrimEnd(',', ';').Replace('_', ' ');
                used[i] = true;
            }
            else if (priority == null && TryPriority(word, out var p))
            {
                priority = p;
                used[i] = true;
            }
            else if (estimate == null && raw.StartsWith('~') && TryEstimate(word[1..], out var minutes))
            {
                estimate = minutes;
                used[i] = true;
            }
            else if (date == null && TryDate(word, today, out var d))
            {
                date = d;
                used[i] = true;
            }
            else if (time == null && TryTime(word, out var t))
            {
                time = t;
                used[i] = true;
            }
            else if (Prepositions.Contains(word) && i + 1 < tokens.Length)
            {
                // «в пятницу», «до 25.12», «к 18:00», «в 18»: предлог уходит вместе со сроком
                var next = Normalize(tokens[i + 1]);
                if (date == null && TryDate(next, today, out d))
                    date = d;
                else if (time == null && TryTime(next, out t))
                    time = t;
                else if (time == null && word is "в" or "к" or "до" && TryHour(next, out t))
                    time = t;
                else
                    continue;
                used[i] = used[i + 1] = true;
            }
        }

        DateTime? due = (date, time) switch
        {
            ({ } d1, { } t1) => d1.ToDateTime(t1),
            ({ } d2, null) => d2.ToDateTime(new TimeOnly(23, 59)),
            (null, { } t3) => today.ToDateTime(t3) > nowLocal ? today.ToDateTime(t3) : today.AddDays(1).ToDateTime(t3),
            _ => null
        };

        var title = string.Join(' ', tokens.Where((_, i) => !used[i])).Trim();
        return new QuickAddResult(title, due, priority, string.IsNullOrWhiteSpace(category) ? null : category,
            estimate);
    }

    /// <summary>Нижний регистр, без завершающих знаков препинания: «завтра,» → «завтра».</summary>
    private static string Normalize(string token) => token.TrimEnd(',', ';', '!', '?').ToLowerInvariant() is { Length: > 0 } s
        ? s
        : token.ToLowerInvariant(); // «!» и «!!» не обрезаем до пустой строки

    private static bool TryPriority(string word, out TaskPriority priority)
    {
        priority = word switch
        {
            "!" => TaskPriority.High,
            "!!" or "!!!" => TaskPriority.Critical,
            "!низкий" or "!low" => TaskPriority.Low,
            "!высокий" => TaskPriority.High,
            "!критический" or "!срочно" => TaskPriority.Critical,
            _ => (TaskPriority)(-1)
        };
        return priority >= 0;
    }

    private static bool TryDate(string word, DateOnly today, out DateOnly date)
    {
        switch (word)
        {
            case "сегодня":
                date = today;
                return true;
            case "завтра":
                date = today.AddDays(1);
                return true;
            case "послезавтра":
                date = today.AddDays(2);
                return true;
        }

        if (WeekDays.TryGetValue(word, out var dow))
        {
            // ближайший такой день после сегодняшнего («пт» в пятницу — следующая пятница)
            var shift = ((int)dow - (int)today.DayOfWeek + 7) % 7;
            date = today.AddDays(shift == 0 ? 7 : shift);
            return true;
        }

        var m = DateRegex().Match(word);
        if (m.Success)
        {
            var day = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var month = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var year = today.Year;
            if (m.Groups[3].Success)
            {
                year = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                if (year < 100)
                    year += 2000;
            }
            if (month is >= 1 and <= 12 && year is >= 2000 and <= 2100 && day >= 1 && day <= DateTime.DaysInMonth(year, month))
            {
                date = new DateOnly(year, month, day);
                if (!m.Groups[3].Success && date < today)
                    date = date.AddYears(1); // «05.01» в декабре — январь следующего года
                return true;
            }
        }

        date = default;
        return false;
    }

    private static bool TryTime(string word, out TimeOnly time) =>
        TimeOnly.TryParseExact(word, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>«18» после предлога «в» — 18:00.</summary>
    private static bool TryHour(string word, out TimeOnly time)
    {
        time = default;
        if (!int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var hour) || hour > 23)
            return false;
        time = new TimeOnly(hour, 0);
        return true;
    }

    private static bool TryEstimate(string text, out int minutes)
    {
        minutes = 0;
        var m = EstimateRegex().Match(text.Replace(',', '.'));
        if (!m.Success || (!m.Groups["h"].Success && !m.Groups["m"].Success))
            return false;
        double total = 0;
        if (m.Groups["h"].Success)
            total += double.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture) * 60;
        if (m.Groups["m"].Success)
            total += int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
        minutes = (int)Math.Round(total);
        return minutes is > 0 and <= 60 * 24 * 7;
    }

    [GeneratedRegex(@"^(\d{1,2})\.(\d{1,2})(?:\.(\d{2}|\d{4}))?$")]
    private static partial Regex DateRegex();

    // «1.5ч», «2ч30м», «30м», «30мин», «30»
    [GeneratedRegex(@"^(?:(?<h>\d+(?:\.\d+)?)(?:ч|час|часа|часов|h))?(?:(?<m>\d+)(?:м|мин|m|min)?)?$")]
    private static partial Regex EstimateRegex();
}
