using Microsoft.EntityFrameworkCore;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;

namespace TaskPlanner.Data;

/// <summary>Репозиторий зависимостей на EF Core (таблица <c>dependency</c>).</summary>
public sealed class EfDependencyRepository(IDbContextFactory<AppDbContext> factory) : IDependencyRepository
{
    public async Task<IReadOnlyList<Dependency>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Dependencies.AsNoTracking().ToListAsync(ct);
    }

    public async Task AddAsync(Dependency dependency, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Dependencies.Add(new Dependency
        {
            PredecessorId = dependency.PredecessorId,
            SuccessorId = dependency.SuccessorId
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveAsync(Guid predecessorId, Guid successorId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Dependencies
            .Where(d => d.PredecessorId == predecessorId && d.SuccessorId == successorId)
            .ExecuteDeleteAsync(ct);
    }
}
