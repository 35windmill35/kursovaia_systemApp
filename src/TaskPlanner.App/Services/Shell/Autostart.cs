using Microsoft.Win32;

namespace TaskPlanner.App.Services.Shell;

/// <summary>
/// Автозапуск при входе в Windows (ФТ-3, PLAN 1.15): значение в
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> — права администратора не нужны.
/// При автозапуске программа стартует свёрнутой в трей (ключ <c>--minimized</c>).
/// </summary>
public static class Autostart
{
    public const string MinimizedArgument = "--minimized";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "TaskPlanner";

    private static string? ExePath => Environment.ProcessPath;

    private static string Command => $"\"{ExePath}\" {MinimizedArgument}";

    /// <summary>Включён ли автозапуск именно этой копии программы.</summary>
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string value && ExePath != null
               && value.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Включён ли автозапуск, но для другой копии (например, папка с программой переехала).</summary>
    public static string? OtherCopyPath()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string value && !IsEnabled() ? value : null;
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled)
        {
            if (ExePath == null)
                throw new InvalidOperationException("Не удалось определить путь к программе.");
            key.SetValue(ValueName, Command, RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
