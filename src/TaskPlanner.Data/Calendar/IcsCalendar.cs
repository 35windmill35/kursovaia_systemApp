using System.Text;
using System.Text.Json;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using Microsoft.EntityFrameworkCore;
using TaskPlanner.Core.Calendar;
using TaskPlanner.Core.Planning;
using IcalCalendar = Ical.Net.Calendar;
using IcalEvent = Ical.Net.CalendarComponents.CalendarEvent;
using CalendarEventRow = TaskPlanner.Core.Entities.CalendarEvent;

namespace TaskPlanner.Data.Calendar;

/// <summary>Разбор и формирование iCalendar (.ics) на основе Ical.Net (ФТ-6).</summary>
public static class IcsFormat
{
    /// <summary>
    /// События в окне [from, to). Повторяющиеся события разворачиваются в отдельные экземпляры
    /// с идентификатором «UID/начало», поэтому каждый экземпляр импортируется и обновляется независимо.
    /// События «на весь день» начинаются в местную полночь.
    /// </summary>
    public static List<ImportedEvent> Parse(string ics, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone)
    {
        IcalCalendar calendar;
        try
        {
            calendar = IcalCalendar.Load(ics) ?? throw new FormatException();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new FormatException("Файл не похож на календарь iCalendar (.ics).", ex);
        }

        var result = new List<ImportedEvent>();
        var occurrences = calendar.GetOccurrences(new CalDateTime(from.UtcDateTime, "UTC"), new CalDateTime(to.UtcDateTime, "UTC"));
        foreach (var o in occurrences)
        {
            if (o.Source is not IcalEvent ev || string.Equals(ev.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
                continue;

            DateTimeOffset start, end;
            if (ev.IsAllDay)
            {
                var day = o.Period.StartTime.Value.Date;
                var endDay = o.Period.EndTime?.Value.Date ?? day.AddDays(1);
                if (endDay <= day) endDay = day.AddDays(1);
                start = new DateTimeOffset(day, zone.GetUtcOffset(day));
                end = new DateTimeOffset(endDay, zone.GetUtcOffset(endDay));
            }
            else
            {
                start = new DateTimeOffset(o.Period.StartTime.AsUtc, TimeSpan.Zero);
                var endUtc = o.Period.EndTime?.AsUtc ?? (ev.Duration > TimeSpan.Zero ? o.Period.StartTime.AsUtc + ev.Duration : o.Period.StartTime.AsUtc);
                end = new DateTimeOffset(endUtc, TimeSpan.Zero);
            }

            var uid = string.IsNullOrWhiteSpace(ev.Uid) ? $"{ev.Summary}|{start:O}" : ev.Uid;
            var isRecurring = ev.RecurrenceRules.Count > 0 || ev.RecurrenceDates.Count > 0 || ev.RecurrenceId != null;
            var externalId = isRecurring ? $"{uid}/{start.UtcDateTime:yyyyMMddTHHmmssZ}" : uid;

            result.Add(new ImportedEvent(externalId, ev.Summary ?? string.Empty, start, end, ev.IsAllDay, ev.Description));
        }
        return result;
    }

    /// <summary>План работы (слоты задач) в формате iCalendar — для экспорта в любой календарь.</summary>
    public static string ExportPlan(IEnumerable<AgendaEntry> entries)
    {
        var calendar = new IcalCalendar { ProductId = "-//TaskPlanner//План работы//RU" };
        foreach (var e in entries.Where(e => e.Kind == AgendaKind.Task))
        {
            calendar.Events.Add(new IcalEvent
            {
                Uid = $"{e.SlotId ?? Guid.NewGuid()}@taskplanner",
                Summary = e.Title,
                Description = e.IsFixed ? "Закреплено в планировщике" : "Запланировано планировщиком",
                DtStart = new CalDateTime(e.Start.UtcDateTime, "UTC"),
                DtEnd = new CalDateTime(e.End.UtcDateTime, "UTC")
            });
        }
        return new CalendarSerializer().SerializeToString(calendar);
    }
}

/// <summary>Читает .ics из файла или по адресу (http/https/webcal).</summary>
public sealed class IcsSourceReader(HttpClient http, TimeZoneInfo zone) : ICalendarSourceReader
{
    public async Task<IReadOnlyList<ImportedEvent>> ReadAsync(string source, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        string text;
        if (source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
        {
            var url = source.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase) ? "https://" + source[9..] : source;
            text = await http.GetStringAsync(url, ct);
        }
        else
        {
            if (!File.Exists(source))
                throw new FileNotFoundException($"Файл не найден: {source}");
            text = await File.ReadAllTextAsync(source, Encoding.UTF8, ct);
        }
        return IcsFormat.Parse(text, from, to, zone);
    }
}

/// <summary>Импортированные события (таблица calendar_event).</summary>
public sealed class EfCalendarRepository(IDbContextFactory<AppDbContext> factory) : ICalendarRepository
{
    public async Task<IReadOnlyList<CalendarEventRow>> ListByCalendarAsync(string calendarId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.CalendarEvents.AsNoTracking().Where(e => e.CalendarId == calendarId).ToListAsync(ct);
    }

    public async Task ApplyAsync(IReadOnlyList<CalendarEventRow> upsert, IReadOnlyList<Guid> delete, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (delete.Count > 0)
            await db.CalendarEvents.Where(e => delete.Contains(e.Id)).ExecuteDeleteAsync(ct);

        var ids = upsert.Select(e => e.Id).ToList();
        var existing = await db.CalendarEvents.Where(e => ids.Contains(e.Id)).Select(e => e.Id).ToListAsync(ct);
        foreach (var e in upsert)
        {
            var row = new CalendarEventRow
            {
                Id = e.Id, CalendarId = e.CalendarId, ExternalEventId = e.ExternalEventId, Title = e.Title,
                StartAt = e.StartAt.ToUniversalTime(), EndAt = e.EndAt.ToUniversalTime(), TaskId = e.TaskId
            };
            if (existing.Contains(e.Id)) db.CalendarEvents.Update(row);
            else db.CalendarEvents.Add(row);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task DeleteCalendarAsync(string calendarId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.CalendarEvents.Where(e => e.CalendarId == calendarId).ExecuteDeleteAsync(ct);
    }
}

/// <summary>Подписки на календари в JSON рядом с настройками (<c>calendars.json</c>).</summary>
public sealed class JsonCalendarSubscriptionStore(string path) : ICalendarSubscriptionStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(JsonSettingsStore.DefaultPath)!, "calendars.json");

    public async Task<IReadOnlyList<CalendarSubscription>> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(path))
            return [];
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<List<CalendarSubscription>>(stream, Options, ct) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public async Task SaveAsync(IReadOnlyList<CalendarSubscription> subscriptions, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        await using (var stream = File.Create(tmp))
            await JsonSerializer.SerializeAsync(stream, subscriptions, Options, ct);
        File.Move(tmp, path, overwrite: true);
    }
}
