using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using TaskPlanner.Core.Monitoring;

namespace TaskPlanner.App.Services.Monitoring;

/// <summary>
/// Монитор активности (ФТ-11) через Win32 API: какое окно на переднем плане и какому процессу оно принадлежит
/// (GetForegroundWindow, GetWindowThreadProcessId), сколько длится бездействие (GetLastInputInfo).
/// Заголовки окон не читаются и никуда не передаются — только имя процесса.
/// </summary>
public sealed class WindowsActivityProbe
{
    private readonly Dictionary<int, (string Name, DateTime CachedAt)> _names = new();

    public ActivitySample Sample(DateTimeOffset now) =>
        new(now, ForegroundProcessName() ?? string.Empty, IdleTime());

    /// <summary>Время с последнего нажатия клавиши или движения мыши.</summary>
    public static TimeSpan IdleTime()
    {
        var info = new Win32.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<Win32.LASTINPUTINFO>() };
        if (!Win32.GetLastInputInfo(ref info))
            return TimeSpan.Zero;
        // Счётчики 32-битные и переполняются раз в 49,7 суток: разность в беззнаковой арифметике остаётся верной
        var idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
        return TimeSpan.FromMilliseconds(idleMs);
    }

    public string? ForegroundProcessName()
    {
        var hwnd = Win32.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return null; // например, экран блокировки
        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == 0 ? null : ProcessName((int)pid);
    }

    /// <summary>Имя процесса по PID; кэш на минуту, чтобы не открывать процесс при каждом замере.</summary>
    private string? ProcessName(int pid)
    {
        if (_names.TryGetValue(pid, out var cached) && DateTime.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(1))
            return cached.Name;
        try
        {
            using var p = Process.GetProcessById(pid);
            var name = MonitoringSettings.NormalizeProcess(p.ProcessName);
            if (_names.Count > 200)
                _names.Clear();
            _names[pid] = (name, DateTime.UtcNow);
            return name;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null; // процесс уже завершился или недоступен
        }
    }
}

/// <summary>
/// Режим фокуса (ФТ-10): сворачивает (ShowWindow SW_MINIMIZE) или просит закрыться (WM_CLOSE)
/// окна отвлекающих программ. Принудительного завершения процессов нет — данные пользователя не теряются.
/// </summary>
public sealed class WindowsDistractionBlocker : IDistractionBlocker
{
    public bool BlockForeground(string processName, FocusAction action)
    {
        var target = MonitoringSettings.NormalizeProcess(processName);
        var hwnd = Win32.GetForegroundWindow();
        if (hwnd == IntPtr.Zero || target.Length == 0 || MonitoringSettings.Protected.Contains(target))
            return false;
        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == Environment.ProcessId || NameOf((int)pid) != target)
            return false;
        Apply(hwnd, action);
        return true;
    }

    public IReadOnlyList<string> BlockRunning(IReadOnlyCollection<string> processNames, FocusAction action)
    {
        var targets = processNames.Select(MonitoringSettings.NormalizeProcess)
            .Where(n => n.Length > 0 && !MonitoringSettings.Protected.Contains(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0)
            return [];

        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hwnd, pid) in MainWindows())
        {
            if (pid == Environment.ProcessId || NameOf(pid) is not { } name || !targets.Contains(name))
                continue;
            if (action == FocusAction.Minimize && Win32.IsIconic(hwnd))
                continue; // уже свёрнуто
            Apply(hwnd, action);
            touched.Add(name);
        }
        return touched.ToList();
    }

    /// <summary>Программы, у которых сейчас есть видимые окна, — для выбора в настройках.</summary>
    public static IReadOnlyList<string> RunningWindowedPrograms()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, pid) in MainWindows())
            if (pid != Environment.ProcessId && NameOf(pid) is { } n && !MonitoringSettings.Protected.Contains(n))
                names.Add(n);
        return names.ToList();
    }

    private static void Apply(IntPtr hwnd, FocusAction action)
    {
        if (action == FocusAction.Close)
            Win32.PostMessageW(hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        else
            Win32.ShowWindow(hwnd, Win32.SW_MINIMIZE);
    }

    /// <summary>Видимые окна верхнего уровня без владельца и с заголовком — «главные» окна программ.</summary>
    private static List<(IntPtr Hwnd, int Pid)> MainWindows()
    {
        var result = new List<(IntPtr, int)>();
        Win32.EnumWindows((hwnd, _) =>
        {
            if (Win32.IsWindowVisible(hwnd) && Win32.GetWindow(hwnd, Win32.GW_OWNER) == IntPtr.Zero
                && Win32.GetWindowTextLengthW(hwnd) > 0)
            {
                Win32.GetWindowThreadProcessId(hwnd, out var pid);
                if (pid != 0)
                    result.Add((hwnd, (int)pid));
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static string? NameOf(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return MonitoringSettings.NormalizeProcess(p.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}

internal static class Win32
{
    public const int WM_CLOSE = 0x0010;
    public const int SW_MINIMIZE = 6;
    public const uint GW_OWNER = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLengthW(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostMessageW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
}
