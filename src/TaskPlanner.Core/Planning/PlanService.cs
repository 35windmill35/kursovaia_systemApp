using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.Core.Planning;

/// <summary>Хранилище плана и импортированных событий календаря.</summary>
public interface IPlanRepository
{
    Task<IReadOnlyList<PlanSlot>> ListSlotsAsync(CancellationToken ct = default);

    /// <summary>Атомарно заменяет все незакреплённые слоты новыми; закреплённые не трогает.</summary>
    Task ReplaceAutoSlotsAsync(IReadOnlyList<PlanSlot> slots, CancellationToken ct = default);

    Task SetFixedAsync(Guid slotId, bool isFixed, CancellationToken ct = default);

    /// <summary>Переносит слот на новое время и закрепляет его.</summary>
    Task MoveSlotAsync(Guid slotId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default);

    /// <summary>События, пересекающиеся с окном [from, to).</summary>
    Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}

/// <summary>Хранилище настроек планировщика.</summary>
public interface ISettingsStore
{
    Task<PlannerSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(PlannerSettings settings, CancellationToken ct = default);
}

public enum AgendaKind
{
    /// <summary>Работа над задачей по плану.</summary>
    Task,
    /// <summary>Событие календаря — время занято.</summary>
    Busy
}

/// <summary>Строка плана дня.</summary>
public sealed record AgendaEntry(
    DateTimeOffset Start,
    DateTimeOffset End,
    string Title,
    AgendaKind Kind,
    Guid? TaskId = null,
    Guid? SlotId = null,
    bool IsFixed = false,
    bool IsDone = false);

/// <summary>
/// Служба планирования (ФТ-4): собирает снимок из БД, строит план и сохраняет его.
/// </summary>
public sealed class PlanService(
    ITaskRepository tasks,
    IDependencyRepository dependencies,
    IPlanRepository plans,
    ISettingsStore settingsStore,
    IClock clock,
    TimeZoneInfo? timeZone = null)
{
    private readonly TimeZoneInfo _zone = timeZone ?? TimeZoneInfo.Local;

    /// <summary>Последний построенный план (для показа предупреждений).</summary>
    public PlanResult? LastResult { get; private set; }

    public TimeZoneInfo TimeZone => _zone;

    public Task<PlannerSettings> GetSettingsAsync(CancellationToken ct = default) => settingsStore.LoadAsync(ct);

    public async Task SaveSettingsAsync(PlannerSettings settings, CancellationToken ct = default)
    {
        if (settings.Validate() is { } error)
            throw new ValidationException(error);
        await settingsStore.SaveAsync(settings, ct);
    }

    /// <summary>
    /// Перестраивает план. Задачи, чей прошлый (незакреплённый) слот уже прошёл, а сами они не выполнены,
    /// считаются перенесёнными: их счётчик переносов растёт — это поднимает их приоритет (aging).
    /// </summary>
    public async Task<PlanResult> ReplanAsync(CancellationToken ct = default)
    {
        var now = clock.Now;
        var settings = await settingsStore.LoadAsync(ct);
        var all = await tasks.ListAsync(new TaskFilter { IncludeArchived = true }, ct);
        var open = all.Where(t => !t.IsClosed).ToList();
        var openIds = open.Select(t => t.Id).ToHashSet();
        var slots = await plans.ListSlotsAsync(ct);
        // Задачи с пропущенным слотом получают +1 к счётчику переносов (aging).

        // Aging: прошлый план не выполнен — задача перенесена.
        var missed = slots
            .Where(s => !s.IsFixed && s.EndAt <= now && openIds.Contains(s.TaskId))
            .Select(s => s.TaskId)
            .ToHashSet();
        foreach (var t in open.Where(t => missed.Contains(t.Id)))
        {
            t.PostponeCount++;
            await tasks.UpdateAsync(t, ct);
        }

        var input = await BuildInputAsync(now, settings, all, slots, ct);
        var result = Scheduler.Build(input);

        await plans.ReplaceAutoSlotsAsync(result.Slots, ct);
        LastResult = result;
        return result;
    }

    /// <summary>
    /// Режим «что если» (ФТ-4): строит план на копии текущего снимка с изменённой стратегией
    /// и/или гипотетической задачей и сравнивает с планом по текущим настройкам. В БД ничего не пишется.
    /// </summary>
    public async Task<PlanComparison> PreviewAsync(WhatIfScenario scenario, CancellationToken ct = default)
    {
        var now = clock.Now;
        var settings = await settingsStore.LoadAsync(ct);
        var all = await tasks.ListAsync(new TaskFilter { IncludeArchived = true }, ct);
        var slots = await plans.ListSlotsAsync(ct);
        var baseInput = await BuildInputAsync(now, settings, all, slots, ct);

        var scenarioTasks = baseInput.Tasks.ToList();
        TaskItem? extra = null;
        if (scenario.ExtraTask is { } draft)
        {
            if (string.IsNullOrWhiteSpace(draft.Title))
                throw new ValidationException("Введите название гипотетической задачи.");
            if (draft.EstimateMin is <= 0)
                throw new ValidationException("Оценка гипотетической задачи должна быть больше нуля.");
            extra = new TaskItem
            {
                Title = draft.Title.Trim(),
                EstimateMin = draft.EstimateMin,
                DueAt = draft.DueAt?.ToUniversalTime(),
                Priority = draft.Priority,
                CreatedAt = now.ToUniversalTime()
            };
            scenarioTasks.Add(extra);
        }

        var scenarioInput = baseInput with
        {
            Settings = settings with { Strategy = scenario.Strategy ?? settings.Strategy },
            Tasks = scenarioTasks
        };

        return PlanComparison.Create(Scheduler.Build(baseInput), Scheduler.Build(scenarioInput),
            scenarioTasks, extra?.Id, _zone);
    }

    private async Task<PlanningInput> BuildInputAsync(DateTimeOffset now, PlannerSettings settings,
        IReadOnlyList<TaskItem> all, IReadOnlyList<PlanSlot> slots, CancellationToken ct)
    {
        var open = all.Where(t => !t.IsClosed).ToList();
        var openIds = open.Select(t => t.Id).ToHashSet();
        var events = await plans.ListEventsAsync(now, now.AddDays(settings.HorizonDays + 1), ct);
        var graph = new DependencyGraph((await dependencies.ListAsync(ct)).Select(d => (d.PredecessorId, d.SuccessorId)));

        return new PlanningInput
        {
            Now = now,
            TimeZone = _zone,
            Settings = settings,
            Tasks = open,
            Dependencies = graph,
            CompletedTaskIds = all.Where(t => t.IsClosed).Select(t => t.Id).ToHashSet(),
            // События, импортированные как задачи, время не блокируют — под них время выделяет планировщик.
            Busy = events.Where(e => e.TaskId == null).Select(e => new TimeInterval(e.StartAt, e.EndAt)).ToList(),
            FixedSlots = slots.Where(s => s.IsFixed && openIds.Contains(s.TaskId)).ToList()
        };
    }

    /// <summary>Закрепить слот (планировщик перестанет его двигать) или открепить.</summary>
    public Task SetFixedAsync(Guid slotId, bool isFixed, CancellationToken ct = default) =>
        plans.SetFixedAsync(slotId, isFixed, ct);

    /// <summary>
    /// Перенос слота мышью в календаре (ФТ-6): длительность сохраняется, слот становится закреплённым,
    /// чтобы планировщик его больше не двигал.
    /// </summary>
    public async Task MoveSlotAsync(Guid slotId, DateTimeOffset newStart, CancellationToken ct = default)
    {
        var slot = (await plans.ListSlotsAsync(ct)).FirstOrDefault(s => s.Id == slotId)
                   ?? throw new ValidationException("Интервал плана не найден — план уже перестроен.");
        var duration = slot.EndAt - slot.StartAt;
        await plans.MoveSlotAsync(slotId, newStart, newStart + duration, ct);
    }

    /// <summary>План на день по местному времени: работа над задачами и занятое время, по порядку.</summary>
    public Task<IReadOnlyList<AgendaEntry>> GetAgendaAsync(DateOnly day, CancellationToken ct = default) =>
        GetEntriesAsync(At(day), At(day.AddDays(1)), ct);

    /// <summary>Слоты плана и занятое время, пересекающиеся с окном [from, to).</summary>
    public async Task<IReadOnlyList<AgendaEntry>> GetEntriesAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        var byId = (await tasks.ListAsync(new TaskFilter { IncludeArchived = true }, ct)).ToDictionary(t => t.Id);
        var entries = new List<AgendaEntry>();

        foreach (var s in await plans.ListSlotsAsync(ct))
        {
            if (s.EndAt <= from || s.StartAt >= to || !byId.TryGetValue(s.TaskId, out var t))
                continue;
            entries.Add(new AgendaEntry(s.StartAt, s.EndAt, t.Title, AgendaKind.Task, t.Id, s.Id, s.IsFixed, t.IsClosed));
        }

        foreach (var e in (await plans.ListEventsAsync(from, to, ct)).Where(e => e.TaskId == null))
            entries.Add(new AgendaEntry(e.StartAt, e.EndAt, e.Title, AgendaKind.Busy));

        return entries.OrderBy(e => e.Start).ThenBy(e => e.Kind).ToList();
    }

    public DateTimeOffset At(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, _zone.GetUtcOffset(local));
    }
}
