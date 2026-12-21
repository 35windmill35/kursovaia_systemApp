using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Analytics;
using TaskPlanner.Core.Calendar;
using TaskPlanner.Core.Environments;
using TaskPlanner.Data.Analytics;
using TaskPlanner.Data.Calendar;
using TaskPlanner.Core.Monitoring;
using TaskPlanner.Data.Monitoring;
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
        services.AddSingleton<IActivityRepository, EfActivityRepository>();
        services.AddSingleton<IFocusRepository, EfFocusRepository>();
        services.AddSingleton<ICalendarRepository, EfCalendarRepository>();
        services.AddSingleton<IFactorCalculator>(sp => new PythonFactorCalculator(
            sp.GetService<PythonAnalyticsOptions>() ?? new PythonAnalyticsOptions()));
        services.AddSingleton<ICalendarSubscriptionStore>(new JsonCalendarSubscriptionStore(
            settingsPath is null ? JsonCalendarSubscriptionStore.DefaultPath
                : Path.Combine(Path.GetDirectoryName(settingsPath)!, "calendars.json")));
        // Источник календаря: файл/ссылка .ics или Google Calendar API (PLAN 2.14).
        // OAuth-клиент и хранилище токенов (DPAPI) регистрирует приложение; без них Google просто не настроен.
        services.AddSingleton(sp => new GoogleCalendarClient(
            new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
            sp.GetService<GoogleClientOptions>() ?? new GoogleClientOptions(null, null),
            sp.GetService<IGoogleTokenStore>() ?? new MemoryGoogleTokenStore(),
            sp.GetRequiredService<IClock>(),
            TimeZoneInfo.Local));
        services.AddSingleton<ICalendarSourceReader>(sp => new CompositeCalendarSourceReader(
            new IcsSourceReader(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, TimeZoneInfo.Local),
            sp.GetRequiredService<GoogleCalendarClient>()));
        services.AddSingleton<ISettingsStore>(new JsonSettingsStore(settingsPath ?? JsonSettingsStore.DefaultPath));
        services.AddSingleton<IDatabaseInitializer, DatabaseInitializer>();
        return services;
    }
}

/// <summary>
/// Приводит схему БД к актуальной версии миграциями EF Core (PLAN 1.10).
/// Базы, созданные ранними версиями приложения через EnsureCreated (таблицы есть, истории миграций нет),
/// сначала помечаются как прошедшие миграцию Initial — их схема с ней совпадает, — и дальше
/// получают только новые миграции. Данные при этом не теряются.
/// </summary>
public sealed class DatabaseInitializer(IDbContextFactory<AppDbContext> factory) : IDatabaseInitializer
{
    public const string InitialMigration = "20261219162350_Initial";

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        if (await db.Database.CanConnectAsync(ct) && await IsLegacyDatabaseAsync(db, ct))
        {
            var history = db.GetService<IHistoryRepository>();
            await db.Database.ExecuteSqlRawAsync(history.GetCreateIfNotExistsScript(), ct);
            await db.Database.ExecuteSqlRawAsync(
                history.GetInsertScript(new HistoryRow(InitialMigration, ProductInfo.GetVersion())), ct);
        }

        await db.Database.MigrateAsync(ct);
    }

    /// <summary>Таблица task есть, а записей о миграциях нет — база создана через EnsureCreated.</summary>
    private static async Task<bool> IsLegacyDatabaseAsync(AppDbContext db, CancellationToken ct)
    {
        if ((await db.Database.GetAppliedMigrationsAsync(ct)).Any())
            return false;
        var exists = await db.Database
            .SqlQueryRaw<bool>("SELECT to_regclass('public.task') IS NOT NULL AS \"Value\"")
            .SingleAsync(ct);
        return exists;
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
