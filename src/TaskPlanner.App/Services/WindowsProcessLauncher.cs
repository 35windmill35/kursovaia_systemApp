using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Environments;

namespace TaskPlanner.App.Services;

/// <summary>
/// Системная часть окружений для Windows (ФТ-3, ФТ-8): запуск ресурсов через оболочку,
/// вывод уже открытой программы на передний план, вежливое закрытие (WM_CLOSE) и принудительное завершение.
/// Процесс всегда сверяется по паре «PID + время запуска», чтобы не закрыть чужую программу,
/// получившую тот же PID.
/// </summary>
public sealed class WindowsProcessLauncher : IProcessLauncher
{
    public LaunchOutcome Launch(Resource resource)
    {
        var target = Environment.ExpandEnvironmentVariables(resource.Target.Trim());
        try
        {
            return resource.Type switch
            {
                ResourceType.Application => LaunchApplication(target, resource.Args),
                ResourceType.File => File.Exists(target)
                    ? ShellOpen(target, resource.Args)
                    : LaunchOutcome.Fail("Файл не найден"),
                ResourceType.Folder => Directory.Exists(target)
                    ? ShellOpen("explorer.exe", Quote(target), trackProcess: false)
                    : LaunchOutcome.Fail("Папка не найдена"),
                ResourceType.Url => ShellOpen(target, null, trackProcess: false),
                ResourceType.Command => RunCommand(target, resource.Args),
                _ => LaunchOutcome.Fail("Неизвестный тип ресурса")
            };
        }
        catch (Win32Exception ex)
        {
            return LaunchOutcome.Fail(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return LaunchOutcome.Fail(ex.Message);
        }
    }

    public bool IsAlive(int processId, DateTime startTimeUtc) => Find(processId, startTimeUtc) != null;

    public void RequestClose(int processId, DateTime startTimeUtc)
    {
        using var process = Find(processId, startTimeUtc);
        if (process == null)
            return;
        // WM_CLOSE всем видимым окнам верхнего уровня этого процесса (у программы может быть несколько окон).
        foreach (var hwnd in TopLevelWindows(processId))
            NativeMethods.PostMessage(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    public async Task<bool> WaitForExitAsync(int processId, DateTime startTimeUtc, TimeSpan timeout, CancellationToken ct = default)
    {
        using var process = Find(processId, startTimeUtc);
        if (process == null)
            return true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Kill(int processId, DateTime startTimeUtc)
    {
        using var process = Find(processId, startTimeUtc);
        try
        {
            process?.Kill(entireProcessTree: false);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Уже завершился или нет прав — ничего не делаем.
        }
    }

    // ---------------------------------------------------------------- запуск

    private static LaunchOutcome LaunchApplication(string path, string? args)
    {
        if (!File.Exists(path))
            return LaunchOutcome.Fail("Программа не найдена");

        // Уже запущена эта же программа — выводим её окно на передний план и не запускаем вторую копию.
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            using (p)
            {
                if (!SamePath(p, path) || p.MainWindowHandle == IntPtr.Zero)
                    continue;
                BringToFront(p.MainWindowHandle);
                return new LaunchOutcome(LaunchStatus.AlreadyRunning, p.Id, StartTime(p));
            }
        }

        var process = Process.Start(new ProcessStartInfo(path, args ?? string.Empty)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty
        });
        return Tracked(process);
    }

    /// <summary>Открыть файл/сайт программой по умолчанию.</summary>
    private static LaunchOutcome ShellOpen(string target, string? args, bool trackProcess = true)
    {
        var process = Process.Start(new ProcessStartInfo(target, args ?? string.Empty) { UseShellExecute = true });
        // Если оболочка передала документ уже открытой программе (браузеру, Word), нового процесса нет.
        return trackProcess ? Tracked(process) : Opened(process);
    }

    private static LaunchOutcome RunCommand(string command, string? args)
    {
        var line = string.IsNullOrWhiteSpace(args) ? command : command + " " + args;
        var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + line) { UseShellExecute = true });
        return Tracked(process);
    }

    private static LaunchOutcome Tracked(Process? process)
    {
        if (process == null)
            return new LaunchOutcome(LaunchStatus.Opened);
        using (process)
        {
            try
            {
                return new LaunchOutcome(LaunchStatus.Started, process.Id, StartTime(process));
            }
            catch (InvalidOperationException)
            {
                // Процесс сразу завершился (например, передал работу уже запущенной копии).
                return new LaunchOutcome(LaunchStatus.Opened);
            }
        }
    }

    private static LaunchOutcome Opened(Process? process)
    {
        process?.Dispose();
        return new LaunchOutcome(LaunchStatus.Opened);
    }

    // ---------------------------------------------------------------- вспомогательное

    private static Process? Find(int processId, DateTime startTimeUtc)
    {
        try
        {
            var p = Process.GetProcessById(processId);
            if (!p.HasExited && Math.Abs((StartTime(p) - startTimeUtc).TotalSeconds) < 1)
                return p;
            p.Dispose();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Процесса нет или нет доступа — считаем, что это не наш процесс.
        }
        return null;
    }

    private static DateTime StartTime(Process p) => p.StartTime.ToUniversalTime();

    private static bool SamePath(Process p, string path)
    {
        try
        {
            return string.Equals(p.MainModule?.FileName, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false; // нет доступа к модулю (процесс другого пользователя/разрядности)
        }
    }

    private static string Quote(string path) => "\"" + path.TrimEnd('\\') + "\"";

    private static void BringToFront(IntPtr hwnd)
    {
        if (NativeMethods.IsIconic(hwnd))
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
        NativeMethods.SetForegroundWindow(hwnd);
    }

    private static List<IntPtr> TopLevelWindows(int processId)
    {
        var result = new List<IntPtr>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == processId && NativeMethods.IsWindowVisible(hwnd))
                result.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static class NativeMethods
    {
        public const uint WM_CLOSE = 0x0010;
        public const int SW_RESTORE = 9;

        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShowWindow(IntPtr hwnd, int command);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    }
}
