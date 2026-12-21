using Microsoft.EntityFrameworkCore;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Environments;

namespace TaskPlanner.Data;

/// <summary>Шаблоны окружений (<c>environment</c>) и ресурсы (<c>resource</c>).</summary>
public sealed class EfEnvironmentRepository(IDbContextFactory<AppDbContext> factory) : IEnvironmentRepository
{
    public async Task<IReadOnlyList<TaskEnvironment>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var list = await db.Environments.AsNoTracking()
            .Include(e => e.Resources)
            .OrderBy(e => e.Name)
            .ToListAsync(ct);
        foreach (var e in list)
            e.Resources = e.Resources.OrderBy(r => r.LaunchOrder).ToList();
        return list;
    }

    public async Task<TaskEnvironment?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var env = await db.Environments.AsNoTracking().Include(e => e.Resources).FirstOrDefaultAsync(e => e.Id == id, ct);
        if (env != null)
            env.Resources = env.Resources.OrderBy(r => r.LaunchOrder).ToList();
        return env;
    }

    public async Task SaveAsync(TaskEnvironment environment, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        await db.Resources.Where(r => r.EnvironmentId == environment.Id).ExecuteDeleteAsync(ct);
        var exists = await db.Environments.AnyAsync(e => e.Id == environment.Id, ct);
        var row = new TaskEnvironment { Id = environment.Id, Name = environment.Name };
        if (exists)
            db.Environments.Update(row);
        else
            db.Environments.Add(row);
        db.Resources.AddRange(environment.Resources.Select(Copy));

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // Ресурсы шаблона удаляются каскадом, у задач environment_id обнуляется (ON DELETE SET NULL).
        await db.Environments.Where(e => e.Id == id).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<Resource>> ListTaskResourcesAsync(Guid taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Resources.AsNoTracking().Where(r => r.TaskId == taskId).OrderBy(r => r.LaunchOrder).ToListAsync(ct);
    }

    public async Task ReplaceTaskResourcesAsync(Guid taskId, IReadOnlyList<Resource> resources, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Resources.Where(r => r.TaskId == taskId).ExecuteDeleteAsync(ct);
        db.Resources.AddRange(resources.Select(Copy));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static Resource Copy(Resource r) => new()
    {
        Id = Guid.NewGuid(),
        EnvironmentId = r.EnvironmentId,
        TaskId = r.TaskId,
        Type = r.Type,
        Target = r.Target,
        Args = r.Args,
        LaunchOrder = r.LaunchOrder
    };
}

/// <summary>Сессии работы (<c>work_session</c>).</summary>
public sealed class EfWorkSessionRepository(IDbContextFactory<AppDbContext> factory) : IWorkSessionRepository
{
    public async Task AddAsync(WorkSession session, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.WorkSessions.Add(new WorkSession
        {
            Id = session.Id,
            TaskId = session.TaskId,
            StartedAt = session.StartedAt.ToUniversalTime(),
            EndedAt = session.EndedAt?.ToUniversalTime()
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Останавливает таймер (ФТ-11): в одной транзакции закрывает открытые интервалы активности
    /// и периоды фокуса этой сессии и саму сессию. Сбой на любом шаге — не меняется ничего,
    /// и в БД не остаётся завершённой сессии с «висящим» интервалом.
    /// </summary>
    public async Task EndAsync(Guid sessionId, DateTimeOffset endedAt, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var startedAt = await db.WorkSessions.Where(s => s.Id == sessionId).Select(s => (DateTimeOffset?)s.StartedAt)
            .FirstOrDefaultAsync(ct) ?? throw new InvalidOperationException("Сессия работы не найдена.");
        var utc = endedAt.ToUniversalTime();
        if (utc <= startedAt)
            utc = startedAt.AddSeconds(1); // часы перевели назад — конец всё равно позже начала

        // Интервал, начавшийся не раньше конца, оказался бы пустым (end_at > start_at) — удаляем
        await db.ActivityIntervals
            .Where(i => i.SessionId == sessionId && i.EndAt == null && i.StartAt >= utc)
            .ExecuteDeleteAsync(ct);
        await db.ActivityIntervals
            .Where(i => i.SessionId == sessionId && i.EndAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.EndAt, utc), ct);

        await db.FocusPeriods
            .Where(f => f.SessionId == sessionId && f.EndAt == null && f.StartAt >= utc)
            .ExecuteDeleteAsync(ct);
        await db.FocusPeriods
            .Where(f => f.SessionId == sessionId && f.EndAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.EndAt, utc), ct);

        await db.WorkSessions
            .Where(s => s.Id == sessionId && s.EndedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.EndedAt, utc), ct);

        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<WorkSession>> ListAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        var f = from.ToUniversalTime();
        var t = to.ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.WorkSessions.AsNoTracking()
            .Include(s => s.Intervals)
            .Where(s => s.StartedAt < t && (s.EndedAt == null || s.EndedAt > f))
            .OrderBy(s => s.StartedAt)
            .ToListAsync(ct);
    }

    public async Task<WorkSession?> GetOpenAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.WorkSessions.AsNoTracking()
            .Where(s => s.EndedAt == null)
            .OrderByDescending(s => s.StartedAt)
            .FirstOrDefaultAsync(ct);
    }
}
