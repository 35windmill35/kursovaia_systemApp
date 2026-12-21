using System.IO;
using System.Text.Json;
using TaskPlanner.Core.Monitoring;
using TaskPlanner.App.Services;

namespace TaskPlanner.App.Services.Shell;

/// <summary>Настройки поведения программы в Windows (раздел «Настройки» → «Система»).</summary>
public sealed record AppPreferences
{
    /// <summary>Оформление: светлое, тёмное или как в Windows (PLAN 1.21).</summary>
    public AppTheme Theme { get; init; } = AppTheme.Light;

    /// <summary>Крестик окна сворачивает программу в трей, а не закрывает её.</summary>
    public bool CloseToTray { get; init; } = true;

    public bool QuickAddHotkeyEnabled { get; init; } = true;
    public string QuickAddHotkey { get; init; } = Hotkey.Default;

    public bool DeadlineNotifications { get; init; } = true;

    /// <summary>За сколько минут до срока напоминать; 0 — только когда срок наступил.</summary>
    public int ReminderLeadMin { get; init; } = 15;

    /// <summary>Подсказка «программа продолжает работать в трее» уже показывалась.</summary>
    public bool TrayHintShown { get; init; }

    // ---------- Учёт времени и режим фокуса (ФТ-10, ФТ-11) ----------

    /// <summary>Во время работы над задачей учитывать, какая программа активна.</summary>
    public bool ActivityMonitoring { get; init; } = true;

    /// <summary>Сколько минут без ввода считать бездействием.</summary>
    public int IdleThresholdMin { get; init; } = 5;

    /// <summary>Отвлекающие программы — имена процессов без «.exe».</summary>
    public string[] DistractingProcesses { get; init; } = ["telegram", "discord", "steam"];

    public FocusAction FocusAction { get; init; } = FocusAction.Minimize;

    /// <summary>Включать фокус автоматически при «Начать работу».</summary>
    public bool AutoFocus { get; init; }

    /// <summary>Длительность фокуса по умолчанию, минут; 0 — до конца работы.</summary>
    public int FocusDefaultMin { get; init; } = 50;

    // ---------- Резервные копии (PLAN 1.11) ----------

    /// <summary>Раз в сутки автоматически сохранять копию базы.</summary>
    public bool BackupAuto { get; init; } = true;

    public string BackupFolder { get; init; } = DefaultBackupFolder;

    /// <summary>Сколько последних копий хранить.</summary>
    public int BackupKeep { get; init; } = 10;

    public DateTimeOffset? BackupLastAt { get; init; }

    public static string DefaultBackupFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "TaskPlanner", "Backups");

    public MonitoringSettings ToMonitoringSettings() => new()
    {
        Enabled = ActivityMonitoring,
        IdleThreshold = TimeSpan.FromMinutes(Math.Clamp(IdleThresholdMin, 1, 60)),
        DistractingProcesses = DistractingProcesses,
        FocusAction = FocusAction
    };
}

/// <summary>Файл %LocalAppData%\TaskPlanner\app.json рядом с settings.json планировщика.</summary>
public sealed class AppPreferencesStore(string path)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskPlanner", "app.json");

    public AppPreferences Load()
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<AppPreferences>(File.ReadAllText(path), Options) ?? new AppPreferences()
                : new AppPreferences();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new AppPreferences(); // повреждённый файл — значения по умолчанию
        }
    }

    public void Save(AppPreferences preferences)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(preferences, Options));
        File.Move(tmp, path, overwrite: true);
    }
}
