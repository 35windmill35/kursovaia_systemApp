using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Planning;

namespace TaskPlanner.Data;

/// <summary>Репозиторий плана (таблица <c>plan_slot</c>) и событий календаря (<c>calendar_event</c>).</summary>
public sealed class EfPlanRepository(IDbContextFactory<AppDbContext> factory) : IPlanRepository
{
    public async Task<IReadOnlyList<PlanSlot>> ListSlotsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.PlanSlots.AsNoTracking().OrderBy(s => s.StartAt).ToListAsync(ct);
    }

    public async Task ReplaceAutoSlotsAsync(IReadOnlyList<PlanSlot> slots, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.PlanSlots.Where(s => !s.IsFixed).ExecuteDeleteAsync(ct);
        db.PlanSlots.AddRange(slots.Select(s => new PlanSlot
        {
            Id = s.Id,
            TaskId = s.TaskId,
            StartAt = s.StartAt.ToUniversalTime(),
            EndAt = s.EndAt.ToUniversalTime(),
            IsFixed = false
        }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task SetFixedAsync(Guid slotId, bool isFixed, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.PlanSlots.Where(s => s.Id == slotId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsFixed, isFixed), ct);
    }

    public async Task MoveSlotAsync(Guid slotId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default)
    {
        var s = start.ToUniversalTime();
        var e = end.ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.PlanSlots.Where(x => x.Id == slotId).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.StartAt, s)
            .SetProperty(x => x.EndAt, e)
            .SetProperty(x => x.IsFixed, true), ct);
    }

    public async Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        var f = from.ToUniversalTime();
        var t = to.ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.CalendarEvents.AsNoTracking()
            .Where(e => e.EndAt > f && e.StartAt < t)
            .OrderBy(e => e.StartAt)
            .ToListAsync(ct);
    }
}

/// <summary>
/// Настройки планировщика в JSON-файле пользователя
/// (по умолчанию <c>%LocalAppData%\TaskPlanner\settings.json</c>): у каждого члена команды — свои.
/// </summary>
public sealed class JsonSettingsStore(string path) : ISettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskPlanner", "settings.json");

    public async Task<PlannerSettings> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(path))
            return new PlannerSettings();
        try
        {
            await using var stream = File.OpenRead(path);
            var settings = await JsonSerializer.DeserializeAsync<PlannerSettings>(stream, Options, ct);
            return settings is { } s && s.Validate() == null ? s : new PlannerSettings();
        }
        catch (JsonException)
        {
            return new PlannerSettings(); // повреждённый файл — работаем с настройками по умолчанию
        }
    }

    public async Task SaveAsync(PlannerSettings settings, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        await using (var stream = File.Create(tmp))
            await JsonSerializer.SerializeAsync(stream, settings, Options, ct);
        File.Move(tmp, path, overwrite: true); // запись целиком или никак
    }
}
