using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Planning;
using TaskPlanner.Core.Services;

namespace TaskPlanner.Core.Calendar;

/// <summary>Событие из внешнего календаря (iCalendar, Google) в окне импорта.</summary>
/// <param name="ExternalId">Устойчивый идентификатор экземпляра события (для повторяющихся — UID + начало).</param>
public sealed record ImportedEvent(
    string ExternalId,
    string Title,
    DateTimeOffset Start,
    DateTimeOffset End,
    bool AllDay = false,
    string? Description = null);

/// <summary>Как импортировать события календаря (ФТ-6).</summary>
public enum CalendarImportMode
{
    /// <summary>Как занятое время: планировщик не ставит туда задачи.</summary>
    Busy,
    /// <summary>Как задачи: срок — конец события, оценка — его длительность; время выделяет планировщик.</summary>
    Tasks
}

/// <summary>Хранилище импортированных событий (таблица calendar_event).</summary>
public interface ICalendarRepository
{
    Task<IReadOnlyList<CalendarEvent>> ListByCalendarAsync(string calendarId, CancellationToken ct = default);

    /// <summary>Атомарно: добавить/обновить <paramref name="upsert"/> и удалить события с id из <paramref name="delete"/>.</summary>
    Task ApplyAsync(IReadOnlyList<CalendarEvent> upsert, IReadOnlyList<Guid> delete, CancellationToken ct = default);

    /// <summary>Удаляет все события календаря (созданные из них задачи остаются).</summary>
    Task DeleteCalendarAsync(string calendarId, CancellationToken ct = default);
}

public sealed record CalendarImportResult(int Added, int Updated, int Removed, int TasksCreated, int Skipped)
{
    public override string ToString()
    {
        var parts = new List<string> { $"новых: {Added}", $"изменено: {Updated}", $"удалено: {Removed}" };
        if (TasksCreated > 0) parts.Add($"создано задач: {TasksCreated}");
        if (Skipped > 0) parts.Add($"пропущено: {Skipped}");
        return string.Join(", ", parts);
    }
}

/// <summary>
/// Импорт событий календаря (ФТ-6). Повторный импорт не создаёт дубликатов: событие узнаётся по паре
/// (календарь, внешний id). Изменённые события обновляются, исчезнувшие из календаря (в окне импорта) — удаляются;
/// задачи, созданные из исчезнувших событий, переносятся в архив, а не удаляются.
/// </summary>
public sealed class CalendarImportService(ICalendarRepository repository, ITaskRepository tasks, IClock clock)
{
    public async Task<CalendarImportResult> ImportAsync(
        string calendarId,
        IReadOnlyList<ImportedEvent> events,
        CalendarImportMode mode,
        bool includeAllDay,
        DateTimeOffset windowFrom,
        DateTimeOffset windowTo,
        CancellationToken ct = default)
    {
        var now = clock.Now.ToUniversalTime();
        var existing = (await repository.ListByCalendarAsync(calendarId, ct))
            .GroupBy(e => e.ExternalEventId)
            .ToDictionary(g => g.Key, g => g.First());

        var incoming = new Dictionary<string, ImportedEvent>();
        var skipped = 0;
        foreach (var e in events)
        {
            var valid = e.End > e.Start && e.End > windowFrom && e.Start < windowTo &&
                        !string.IsNullOrWhiteSpace(e.ExternalId) && (includeAllDay || !e.AllDay);
            if (valid)
                incoming[e.ExternalId] = e;
            else
                skipped++;
        }

        int added = 0, updated = 0, removed = 0, tasksCreated = 0;
        var upsert = new List<CalendarEvent>();
        var delete = new List<Guid>();

        foreach (var e in incoming.Values)
        {
            var title = string.IsNullOrWhiteSpace(e.Title) ? "(без названия)" : e.Title.Trim();
            if (title.Length > 500) title = title[..500];
            var start = e.Start.ToUniversalTime();
            var end = e.End.ToUniversalTime();

            existing.TryGetValue(e.ExternalId, out var row);
            var isNew = row == null;
            row ??= new CalendarEvent { CalendarId = calendarId, ExternalEventId = e.ExternalId };
            var changed = isNew || row.Title != title || row.StartAt != start || row.EndAt != end;
            row.Title = title;
            row.StartAt = start;
            row.EndAt = end;

            if (mode == CalendarImportMode.Tasks)
            {
                var task = row.TaskId is { } taskId ? await tasks.GetAsync(taskId, ct) : null;
                if (task == null)
                {
                    task = new TaskItem
                    {
                        Title = title.Length > TaskService.MaxTitleLength ? title[..TaskService.MaxTitleLength] : title,
                        Description = string.IsNullOrWhiteSpace(e.Description) ? null : e.Description.Trim(),
                        DueAt = end,
                        EstimateMin = Math.Max(5, (int)Math.Round((end - start).TotalMinutes)),
                        CreatedAt = now
                    };
                    await tasks.AddAsync(task, ct);
                    row.TaskId = task.Id;
                    tasksCreated++;
                    changed = true;
                }
                else if (changed && !task.IsClosed)
                {
                    // Событие перенесли — переносим и срок задачи; остальное пользователь мог поменять сам.
                    task.DueAt = end;
                    await tasks.UpdateAsync(task, ct);
                }
            }
            else if (row.TaskId != null)
            {
                row.TaskId = null;   // режим сменили на «занято»: событие снова блокирует время
                changed = true;
            }

            if (!changed)
                continue;
            upsert.Add(row);
            if (isNew) added++; else updated++;
        }

        // Исчезнувшие события (только внутри окна импорта: за его пределами календарь мы не видели).
        foreach (var row in existing.Values.Where(r => !incoming.ContainsKey(r.ExternalEventId)))
        {
            if (!(row.EndAt > windowFrom && row.StartAt < windowTo))
                continue;
            delete.Add(row.Id);
            removed++;
            if (row.TaskId is { } taskId && await tasks.GetAsync(taskId, ct) is { IsClosed: false } task)
            {
                task.Status = TaskItemStatus.Archived;
                await tasks.UpdateAsync(task, ct);
            }
        }

        await repository.ApplyAsync(upsert, delete, ct);
        return new CalendarImportResult(added, updated, removed, tasksCreated, skipped);
    }
}

/// <summary>Подписка на календарь: файл .ics или адрес (http/https), импортируется по команде и по расписанию.</summary>
public sealed record CalendarSubscription
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = string.Empty;

    /// <summary>Путь к файлу .ics или URL.</summary>
    public string Source { get; init; } = string.Empty;

    public CalendarImportMode Mode { get; init; } = CalendarImportMode.Busy;
    public bool IncludeAllDay { get; init; }
    public DateTimeOffset? LastImportAt { get; init; }
    public string? LastResult { get; init; }

    /// <summary>Значение calendar_id для событий этой подписки.</summary>
    public string CalendarId => "ics:" + Id.ToString("N");

    public bool IsUrl => Source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         Source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                         Source.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Читает события из источника подписки в заданном окне (реализация — в TaskPlanner.Data).</summary>
public interface ICalendarSourceReader
{
    Task<IReadOnlyList<ImportedEvent>> ReadAsync(string source, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}

/// <summary>Хранилище подписок на календари.</summary>
public interface ICalendarSubscriptionStore
{
    Task<IReadOnlyList<CalendarSubscription>> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(IReadOnlyList<CalendarSubscription> subscriptions, CancellationToken ct = default);
}

/// <summary>
/// Подписки на календари: добавление, удаление, синхронизация по команде и по расписанию (ФТ-6).
/// </summary>
public sealed class CalendarSyncService(
    ICalendarSubscriptionStore store,
    ICalendarSourceReader reader,
    CalendarImportService importer,
    ICalendarRepository repository,
    ISettingsStore settings,
    IClock clock)
{
    /// <summary>Сколько дней назад от текущего момента захватывает импорт.</summary>
    public const int PastDays = 7;

    public Task<IReadOnlyList<CalendarSubscription>> ListAsync(CancellationToken ct = default) => store.LoadAsync(ct);

    public async Task<CalendarSubscription> AddAsync(string name, string source, CalendarImportMode mode, bool includeAllDay,
        CancellationToken ct = default)
    {
        name = name?.Trim() ?? string.Empty;
        source = source?.Trim() ?? string.Empty;
        if (source.Length == 0)
            throw new ValidationException("Укажите файл .ics или адрес календаря.");
        if (name.Length == 0)
            name = DefaultName(source);

        var list = (await store.LoadAsync(ct)).ToList();
        if (list.Any(s => string.Equals(s.Source, source, StringComparison.OrdinalIgnoreCase)))
            throw new ValidationException("Этот календарь уже подключён.");

        var sub = new CalendarSubscription { Name = name, Source = source, Mode = mode, IncludeAllDay = includeAllDay };
        list.Add(sub);
        await store.SaveAsync(list, ct);
        return sub;
    }

    /// <summary>Имя по умолчанию — имя файла без расширения (разделители путей Windows и URL).</summary>
    internal static string DefaultName(string source)
    {
        var last = source.Split('?', '#')[0].TrimEnd('/', '\\').Split('/', '\\').LastOrDefault() ?? string.Empty;
        var dot = last.LastIndexOf('.');
        var name = dot > 0 ? last[..dot] : last;
        return name.Length > 0 ? name : "Календарь";
    }

    public async Task RemoveAsync(Guid id, CancellationToken ct = default)
    {
        var list = (await store.LoadAsync(ct)).ToList();
        var sub = list.FirstOrDefault(s => s.Id == id);
        if (sub == null)
            return;
        list.Remove(sub);
        await store.SaveAsync(list, ct);
        await repository.DeleteCalendarAsync(sub.CalendarId, ct);
    }

    public async Task<CalendarImportResult> SyncAsync(Guid id, CancellationToken ct = default)
    {
        var sub = (await store.LoadAsync(ct)).FirstOrDefault(s => s.Id == id)
                  ?? throw new ValidationException("Календарь не найден.");
        return await SyncOneAsync(sub, ct);
    }

    /// <summary>Синхронизирует все подписки; ошибка одной не мешает остальным. Возвращает отчёт по каждой.</summary>
    public async Task<IReadOnlyList<(CalendarSubscription Subscription, string Result)>> SyncAllAsync(CancellationToken ct = default)
    {
        var report = new List<(CalendarSubscription, string)>();
        foreach (var sub in await store.LoadAsync(ct))
        {
            try
            {
                report.Add((sub, (await SyncOneAsync(sub, ct)).ToString()));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var message = "ошибка: " + ex.GetBaseException().Message;
                await UpdateAsync(sub with { LastResult = message }, ct);
                report.Add((sub, message));
            }
        }
        return report;
    }

    private async Task<CalendarImportResult> SyncOneAsync(CalendarSubscription sub, CancellationToken ct)
    {
        var now = clock.Now;
        var horizon = (await settings.LoadAsync(ct)).HorizonDays;
        var from = now.AddDays(-PastDays);
        var to = now.AddDays(horizon + 7);

        var events = await reader.ReadAsync(sub.Source, from, to, ct);
        var result = await importer.ImportAsync(sub.CalendarId, events, sub.Mode, sub.IncludeAllDay, from, to, ct);
        await UpdateAsync(sub with { LastImportAt = now, LastResult = result.ToString() }, ct);
        return result;
    }

    private async Task UpdateAsync(CalendarSubscription sub, CancellationToken ct)
    {
        var list = (await store.LoadAsync(ct)).ToList();
        var i = list.FindIndex(s => s.Id == sub.Id);
        if (i < 0)
            return;
        list[i] = sub;
        await store.SaveAsync(list, ct);
    }
}
