using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Planning;

namespace TaskPlanner.Data;

public static class DataServiceCollectionExtensions
{
    /// <summary>Регистрирует контекст PostgreSQL, репозитории и инициализатор БД.</summary>
    public static IServiceCollection AddTaskPlannerData(this IServiceCollection services, string connectionString,
        string? settingsPath = null)
    {
        services.AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(connectionString));
        services.AddSingleton<ITaskRepository, EfTaskRepository>();
        services.AddSingleton<IDependencyRepository, EfDependencyRepository>();
        services.AddSingleton<IPlanRepository, EfPlanRepository>();
        services.AddSingleton<IEnvironmentRepository, EfEnvironmentRepository>();
        services.AddSingleton<IWorkSessionRepository, EfWorkSessionRepository>();
        services.AddSingleton<ISettingsStore>(new JsonSettingsStore(settingsPath ?? JsonSettingsStore.DefaultPath));
        services.AddSingleton<IDatabaseInitializer, DatabaseInitializer>();
        return services;
    }
}

/// <summary>
/// Создаёт схему при первом запуске.
/// TODO (PLAN 1.10): заменить EnsureCreated на миграции — db.Database.MigrateAsync().
/// </summary>
public sealed class DatabaseInitializer(IDbContextFactory<AppDbContext> factory) : IDatabaseInitializer
{
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.EnsureCreatedAsync(ct);
    }
}

/// <summary>Фабрика для инструментов dotnet ef (миграции) — строка подключения разработчика.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("TASKPLANNER_DB")
                 ?? "Host=localhost;Port=5432;Database=taskplanner;Username=postgres;Password=postgres";
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options);
    }
}
