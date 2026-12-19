using System.IO;
using Microsoft.Win32;

namespace TaskPlanner.App.Services;

/// <summary>Установленная программа: название и путь к исполняемому файлу.</summary>
public sealed record InstalledProgram(string Name, string Path)
{
    public override string ToString() => Name;
}

/// <summary>
/// Список установленных программ для выбора в ресурсе окружения (ФТ-7, PLAN 2.20).
/// Источники в реестре Windows: «App Paths» (зарегистрированные исполняемые файлы)
/// и разделы удаления программ (DisplayName + DisplayIcon / InstallLocation) — для машины и пользователя,
/// 64- и 32-разрядные ветки. Показываются только программы, чей .exe существует на диске.
/// </summary>
public static class InstalledPrograms
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Uninstall32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";

    public static IReadOnlyList<InstalledProgram> Load()
    {
        var byPath = new Dictionary<string, InstalledProgram>(StringComparer.OrdinalIgnoreCase);

        void Add(string? name, string? exe)
        {
            exe = CleanPath(exe);
            if (string.IsNullOrWhiteSpace(name) || exe == null || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return;
            if (IsNoise(exe) || !File.Exists(exe))
                return;
            // Название из раздела удаления понятнее имени файла — оно и остаётся.
            if (!byPath.TryGetValue(exe, out var existing) || existing.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                byPath[exe] = new InstalledProgram(name.Trim(), exe);
        }

        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var root in new[] { Uninstall, Uninstall32 })
                ForEachSubKey(hive, root, key =>
                {
                    var name = key.GetValue("DisplayName") as string;
                    if ((key.GetValue("SystemComponent") as int?) == 1 || string.IsNullOrWhiteSpace(name))
                        return;
                    var icon = key.GetValue("DisplayIcon") as string;
                    if (CleanPath(icon) is { } exe && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        Add(name, exe);
                    else if (key.GetValue("InstallLocation") is string dir && Directory.Exists(dir))
                        Add(name, GuessExe(dir, name));
                });

            ForEachSubKey(hive, AppPaths, key =>
            {
                var exe = key.GetValue(null) as string;
                var name = System.IO.Path.GetFileNameWithoutExtension(key.Name.Split('\\').Last());
                Add(name, exe);
            });
        }

        return byPath.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static void ForEachSubKey(RegistryKey hive, string path, Action<RegistryKey> action)
    {
        try
        {
            using var root = hive.OpenSubKey(path);
            if (root == null)
                return;
            foreach (var name in root.GetSubKeyNames())
            {
                try
                {
                    using var key = root.OpenSubKey(name);
                    if (key != null)
                        action(key);
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                    // Нет доступа к отдельному разделу — пропускаем его.
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>"C:\App\app.exe",0 → C:\App\app.exe; переменные окружения раскрываются.</summary>
    private static string? CleanPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var v = Environment.ExpandEnvironmentVariables(value.Trim());
        if (v.StartsWith('"'))
        {
            var end = v.IndexOf('"', 1);
            v = end > 0 ? v[1..end] : v.Trim('"');
        }
        else
        {
            var comma = v.LastIndexOf(',');
            if (comma > 0 && int.TryParse(v[(comma + 1)..].Trim(), out _))
                v = v[..comma];
        }
        return v.Trim();
    }

    /// <summary>В папке установки — .exe, похожий на название программы (или единственный).</summary>
    private static string? GuessExe(string dir, string name)
    {
        try
        {
            var exes = Directory.GetFiles(dir, "*.exe", SearchOption.TopDirectoryOnly).Where(e => !IsNoise(e)).ToList();
            if (exes.Count == 1)
                return exes[0];
            var first = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;
            return exes.FirstOrDefault(e => System.IO.Path.GetFileNameWithoutExtension(e)
                .Contains(first, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Установщики и деинсталляторы в список не попадают.</summary>
    private static bool IsNoise(string exe)
    {
        var file = System.IO.Path.GetFileName(exe).ToLowerInvariant();
        return file.StartsWith("unins") || file.StartsWith("uninst") || file.Contains("uninstall") ||
               file.Contains("setup") || file.Contains("installer") || file == "msiexec.exe" || file.StartsWith("update");
    }
}
