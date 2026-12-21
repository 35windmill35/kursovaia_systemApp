using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace TaskPlanner.App.Services;

/// <summary>Оформление: светлое, тёмное или как в Windows.</summary>
public enum AppTheme
{
    Light,
    Dark,
    System
}

/// <summary>
/// Переключение темы на лету (PLAN 1.21): меняется словарь цветов в ресурсах приложения —
/// все элементы берут цвета через DynamicResource. Заголовок окна тоже переводится в тёмный режим (DWM).
/// </summary>
public static class ThemeManager
{
    private const string LightSource = "Themes/Light.xaml";
    private const string DarkSource = "Themes/Dark.xaml";

    private static AppTheme _selected = AppTheme.Light;
    private static bool _subscribed;

    /// <summary>Сейчас действует тёмная тема (с учётом режима «как в Windows»).</summary>
    public static bool IsDark { get; private set; }

    public static event Action? Changed;

    public static void Apply(AppTheme theme)
    {
        _selected = theme;
        if (!_subscribed)
        {
            // Пользователь сменил тему Windows, пока программа открыта
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category == UserPreferenceCategory.General && _selected == AppTheme.System)
                    Application.Current?.Dispatcher.Invoke(() => Apply(AppTheme.System));
            };
            _subscribed = true;
        }

        var dark = theme == AppTheme.Dark || (theme == AppTheme.System && WindowsUsesDarkTheme());
        var app = Application.Current;
        if (app == null)
            return;

        var merged = app.Resources.MergedDictionaries;
        var colors = merged.FirstOrDefault(d => d.Source != null &&
            (d.Source.OriginalString.EndsWith(LightSource, StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.EndsWith(DarkSource, StringComparison.OrdinalIgnoreCase)));
        var wanted = new ResourceDictionary
        {
            Source = new Uri("/TaskPlanner;component/" + (dark ? DarkSource : LightSource), UriKind.Relative)
        };
        if (colors == null)
            merged.Insert(0, wanted);
        else if (!colors.Source!.OriginalString.EndsWith(dark ? DarkSource : LightSource, StringComparison.OrdinalIgnoreCase))
            merged[merged.IndexOf(colors)] = wanted;

        IsDark = dark;
        foreach (Window w in app.Windows)
            ApplyTitleBar(w);
        Changed?.Invoke();
    }

    /// <summary>Тёмный заголовок окна в Windows 10 (20H1+) и 11; на старых версиях просто ничего не меняется.</summary>
    public static void ApplyTitleBar(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            window.SourceInitialized -= OnSourceInitialized;
            window.SourceInitialized += OnSourceInitialized;
            return;
        }
        var value = IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
    }

    private static void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (sender is Window w)
        {
            w.SourceInitialized -= OnSourceInitialized;
            ApplyTitleBar(w);
        }
    }

    /// <summary>Параметр Windows «Режим приложений по умолчанию»: 0 — тёмный.</summary>
    public static bool WindowsUsesDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
