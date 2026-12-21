using Microsoft.EntityFrameworkCore;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Monitoring;

namespace TaskPlanner.Data.Monitoring;

/// <summary>Интервалы активности (<c>activity_interval</c>, ФТ-11).</summary>
public sealed class EfActivityRepository(IDbContextFactory<AppDbContext> factory) : IActivityRepository
{
    public async Task AddAsync(ActivityInterval interval, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.ActivityIntervals.Add(new ActivityInterval
        {
            Id = interval.Id,
            SessionId = interval.SessionId,
            ProcessName = Truncate(interval.ProcessName, 260),
            Kind = interval.Kind,
            StartAt = interval.StartAt.ToUniversalTime(),
            EndAt = interval.EndAt?.ToUniversalTime()
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task EndAsync(Guid intervalId, DateTimeOffset endAt, CancellationToken ct = default)
    {
        var utc = endAt.ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.ActivityIntervals.Where(i => i.Id == intervalId && i.StartAt < utc)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.EndAt, utc), ct);
    }

    public async Task CloseOpenAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default)
    {
        var utc = at.ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.ActivityIntervals.Where(i => i.SessionId == sessionId && i.EndAt == null && i.StartAt >= utc)
            .ExecuteDeleteAsync(ct);
        await db.ActivityIntervals.Where(i => i.SessionId == sessionId && i.EndAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.EndAt, utc), ct);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>Периоды режима фокуса (<c>focus_period</c>, ФТ-10).</summary>
public sealed class EfFocusRepository(IDbContextFactory<AppDbContext> factory) : IFocusRepository
{
    public async Task AddAsync(FocusPeriod period, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.FocusPeriods.Add(new FocusPeriod
        {
            Id = period.Id,
            SessionId = period.SessionId,
            StartAt = period.StartAt.ToUniversalTime(),
            PlannedEndAt = period.PlannedEndAt?.ToUniversalTime(),
            EndAt = period.EndAt?.ToUniversalTime(),
            EndedEarly = period.EndedEarly,
            BlockedCount = period.BlockedCount
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task EndAsync(Guid periodId, DateTimeOffset endAt, bool endedEarly, int blockedCount,
        CancellationToken ct = default)
    {
        var utc = endAt.ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.FocusPeriods.Where(f => f.Id == periodId && f.StartAt < utc)
            .ExecuteUpdateAsync(u => u
                .SetProperty(f => f.EndAt, utc)
                .SetProperty(f => f.EndedEarly, endedEarly)
                .SetProperty(f => f.BlockedCount, blockedCount), ct);
    }

    public async Task CloseOpenAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default)
    {
        var utc = at.ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.FocusPeriods.Where(f => f.SessionId == sessionId && f.EndAt == null && f.StartAt >= utc)
            .ExecuteDeleteAsync(ct);
        await db.FocusPeriods.Where(f => f.SessionId == sessionId && f.EndAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.EndAt, utc), ct);
    }

    public async Task<IReadOnlyList<FocusPeriod>> ListAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        var f = from.ToUniversalTime();
        var t = to.ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.FocusPeriods.AsNoTracking()
            .Where(p => p.StartAt >= f && p.StartAt < t)
            .OrderBy(p => p.StartAt)
            .ToListAsync(ct);
    }
}
