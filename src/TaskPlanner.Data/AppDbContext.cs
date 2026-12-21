using System.Text;
using Microsoft.EntityFrameworkCore;
using TaskPlanner.Core.Entities;

namespace TaskPlanner.Data;

/// <summary>
/// Контекст базы данных PostgreSQL. Схема соответствует ER-диаграмме промежуточного отчёта (рис. 2):
/// имена таблиц и столбцов в snake_case, первичные ключи UUID, время — timestamptz.
/// </summary>
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<TaskItem> Tasks => Set<TaskItem>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<TaskEnvironment> Environments => Set<TaskEnvironment>();
    public DbSet<Resource> Resources => Set<Resource>();
    public DbSet<Dependency> Dependencies => Set<Dependency>();
    public DbSet<PlanSlot> PlanSlots => Set<PlanSlot>();
    public DbSet<WorkSession> WorkSessions => Set<WorkSession>();
    public DbSet<ActivityInterval> ActivityIntervals => Set<ActivityInterval>();
    public DbSet<CalendarEvent> CalendarEvents => Set<CalendarEvent>();
    public DbSet<FocusPeriod> FocusPeriods => Set<FocusPeriod>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Category>(e =>
        {
            e.ToTable("category");
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.HasIndex(x => x.Name).IsUnique();
        });

        b.Entity<TaskEnvironment>(e =>
        {
            e.ToTable("environment");
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.HasMany(x => x.Resources).WithOne().HasForeignKey(r => r.EnvironmentId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<TaskItem>(e =>
        {
            e.ToTable("task", t =>
                t.HasCheckConstraint("ck_task_estimate_positive", "estimate_min IS NULL OR estimate_min > 0"));
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.RecurrenceRule).HasMaxLength(100);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Priority).HasConversion<int>();
            e.Ignore(x => x.IsClosed);

            e.HasOne(x => x.Category).WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Environment).WithMany().HasForeignKey(x => x.EnvironmentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Parent).WithMany(x => x.Subtasks).HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => x.DueAt);
            e.HasIndex(x => x.Status);
        });

        b.Entity<Dependency>(e =>
        {
            e.ToTable("dependency", t =>
                t.HasCheckConstraint("ck_dependency_not_self", "predecessor_id <> successor_id"));
            e.HasKey(x => new { x.PredecessorId, x.SuccessorId });
            e.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.PredecessorId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.SuccessorId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Resource>(e =>
        {
            // Ресурс принадлежит либо шаблону окружения, либо задаче — ровно одно из двух.
            e.ToTable("resource", t => t.HasCheckConstraint("ck_resource_single_owner",
                "(environment_id IS NULL) <> (task_id IS NULL)"));
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Target).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Args).HasMaxLength(1000);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PlanSlot>(e =>
        {
            e.ToTable("plan_slot", t => t.HasCheckConstraint("ck_plan_slot_range", "end_at > start_at"));
            e.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.StartAt);
        });

        b.Entity<WorkSession>(e =>
        {
            e.ToTable("work_session", t => t.HasCheckConstraint("ck_work_session_range",
                "ended_at IS NULL OR ended_at > started_at"));
            e.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Intervals).WithOne().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ActivityInterval>(e =>
        {
            e.ToTable("activity_interval", t => t.HasCheckConstraint("ck_activity_interval_range",
                "end_at IS NULL OR end_at > start_at"));
            e.Property(x => x.ProcessName).HasMaxLength(260).IsRequired();
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
        });

        // Режим фокуса (ФТ-10): досрочные отключения и число заблокированных программ — для статистики
        b.Entity<FocusPeriod>(e =>
        {
            e.ToTable("focus_period", t =>
            {
                t.HasCheckConstraint("ck_focus_period_range", "end_at IS NULL OR end_at > start_at");
                t.HasCheckConstraint("ck_focus_period_planned", "planned_end_at IS NULL OR planned_end_at > start_at");
                t.HasCheckConstraint("ck_focus_period_blocked", "blocked_count >= 0");
            });
            e.HasOne<WorkSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.StartAt);
        });

        b.Entity<CalendarEvent>(e =>
        {
            e.ToTable("calendar_event", t => t.HasCheckConstraint("ck_calendar_event_range", "end_at >= start_at"));
            e.Property(x => x.CalendarId).HasMaxLength(255).IsRequired();
            e.Property(x => x.ExternalEventId).HasMaxLength(1024).IsRequired();
            e.Property(x => x.Title).HasMaxLength(500);
            // Повторный импорт не создаёт дубликатов.
            e.HasIndex(x => new { x.CalendarId, x.ExternalEventId }).IsUnique();
            e.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.SetNull);
        });

        ApplySnakeCase(b);
    }

    /// <summary>Переводит имена столбцов, ключей и индексов в snake_case (DueAt → due_at).</summary>
    private static void ApplySnakeCase(ModelBuilder b)
    {
        foreach (var entity in b.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
                property.SetColumnName(ToSnakeCase(property.Name));

            foreach (var key in entity.GetKeys())
                key.SetName(ToSnakeCase(key.GetName() ?? string.Empty));

            foreach (var fk in entity.GetForeignKeys())
                fk.SetConstraintName(ToSnakeCase(fk.GetConstraintName() ?? string.Empty));

            foreach (var index in entity.GetIndexes())
                index.SetDatabaseName(ToSnakeCase(index.GetDatabaseName() ?? string.Empty));
        }
    }

    internal static string ToSnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && name[i - 1] != '_' && (char.IsLower(name[i - 1]) ||
                    (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                    sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
