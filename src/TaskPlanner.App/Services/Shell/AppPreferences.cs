using System.IO;
using System.Text.Json;

namespace TaskPlanner.App.Services.Shell;

/// <summary>Настройки поведения программы в Windows (раздел «Настройки» → «Система»).</summary>
public sealed record AppPreferences
{
    /// <summary>Крестик окна сворачивает программу в трей, а не закрывает её.</summary>
    public bool CloseToTray { get; init; } = true;

    public bool QuickAddHotkeyEnabled { get; init; } = true;
    public string QuickAddHotkey { get; init; } = Hotkey.Default;

    public bool DeadlineNotifications { get; init; } = true;

    /// <summary>За сколько минут до срока напоминать; 0 — только когда срок наступил.</summary>
    public int ReminderLeadMin { get; init; } = 15;

    /// <summary>Подсказка «программа продолжает работать в трее» уже показывалась.</summary>
    public bool TrayHintShown { get; init; }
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
