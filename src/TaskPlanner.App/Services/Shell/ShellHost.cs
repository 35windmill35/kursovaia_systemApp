using System.Windows.Media;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using static TaskPlanner.App.Services.Shell.NativeShell;

namespace TaskPlanner.App.Services.Shell;

/// <summary>
/// Невидимое окно Windows, через которое приложение получает системные сообщения (ФТ-3):
/// щелчки по значку в области уведомлений (Shell_NotifyIcon), глобальное сочетание клавиш (RegisterHotKey)
/// и просьбу второго запущенного экземпляра показать окно (широковещательное сообщение).
/// Окно верхнего уровня, а не message-only: только такие получают широковещательные сообщения,
/// в том числе «TaskbarCreated» после перезапуска Проводника.
/// </summary>
public sealed class ShellHost : IDisposable
{
    private const int TrayIconId = 1;
    private const int QuickAddHotkeyId = 1;
    private const int TrayCallbackMessage = WM_APP + 1;
    private const string ShowMessageName = "TaskPlanner.ShowMainWindow";

    private static readonly int ShowMessage = RegisterWindowMessageW(ShowMessageName);
    private static readonly int TaskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

    private HwndSource? _window;
    private IntPtr _icon;
    private string _tooltip = string.Empty;
    private bool _iconAdded;
    private bool _hotkeyRegistered;

    /// <summary>Щелчок левой кнопкой по значку.</summary>
    public event Action? TrayClicked;

    /// <summary>Щелчок правой кнопкой: точка курсора в единицах WPF.</summary>
    public event Action<Point>? TrayMenuRequested;

    public event Action? BalloonClicked;
    public event Action? HotkeyPressed;

    /// <summary>Пользователь запустил программу ещё раз — показать окно уже запущенной.</summary>
    public event Action? ShowRequested;

    public bool IsHotkeyRegistered => _hotkeyRegistered;

    /// <summary>Вызывается вторым экземпляром: попросить первый показать окно и разрешить ему выйти на передний план.</summary>
    public static void SignalRunningInstance()
    {
        AllowSetForegroundWindow(ASFW_ANY);
        PostMessageW(HWND_BROADCAST, ShowMessage, IntPtr.Zero, IntPtr.Zero);
    }

    public void Start(string iconPath, string tooltip)
    {
        var parameters = new HwndSourceParameters("TaskPlanner.ShellHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0, // без WS_VISIBLE — окно не показывается
            ExtendedWindowStyle = WS_EX_TOOLWINDOW // и не попадает в Alt+Tab
        };
        _window = new HwndSource(parameters);
        _window.AddHook(WndProc);

        _tooltip = tooltip;
        if (File.Exists(iconPath))
            _icon = LoadImageW(IntPtr.Zero, iconPath, IMAGE_ICON,
                GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON), LR_LOADFROMFILE);
        AddTrayIcon();
    }

    /// <summary>Всплывающее уведомление у значка; в Windows 10/11 показывается как системное уведомление.</summary>
    public void ShowNotification(string title, string text)
    {
        if (!_iconAdded)
            return;
        var data = NewData(NIF_INFO);
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(text, 255);
        data.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    /// <summary>Регистрирует глобальное сочетание. False — сочетание уже занято другой программой.</summary>
    public bool RegisterQuickAddHotkey(Hotkey? hotkey)
    {
        UnregisterQuickAddHotkey();
        if (hotkey == null || _window == null)
            return false;
        _hotkeyRegistered = RegisterHotKey(_window.Handle, QuickAddHotkeyId, hotkey.NativeModifiers, hotkey.VirtualKey);
        return _hotkeyRegistered;
    }

    public void UnregisterQuickAddHotkey()
    {
        if (_hotkeyRegistered && _window != null)
            UnregisterHotKey(_window.Handle, QuickAddHotkeyId);
        _hotkeyRegistered = false;
    }

    /// <summary>Чтобы контекстное меню закрывалось при щелчке мимо, его окно должно стать активным.</summary>
    public static void ActivatePopup(Visual popupContent)
    {
        if (PresentationSource.FromVisual(popupContent) is HwndSource source)
            SetForegroundWindow(source.Handle);
    }

    private void AddTrayIcon()
    {
        if (_window == null)
            return;
        var data = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        data.uCallbackMessage = TrayCallbackMessage;
        data.hIcon = _icon;
        data.szTip = Truncate(_tooltip, 127);
        _iconAdded = Shell_NotifyIconW(NIM_ADD, ref data);
    }

    private NOTIFYICONDATAW NewData(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _window!.Handle,
        uID = TrayIconId,
        uFlags = flags,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == TrayCallbackMessage)
        {
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case WM_LBUTTONUP:
                    TrayClicked?.Invoke();
                    break;
                case WM_RBUTTONUP:
                    TrayMenuRequested?.Invoke(CursorPosition());
                    break;
                case NIN_BALLOONUSERCLICK:
                    BalloonClicked?.Invoke();
                    break;
            }
            handled = true;
        }
        else if (msg == WM_HOTKEY && wParam.ToInt32() == QuickAddHotkeyId)
        {
            HotkeyPressed?.Invoke();
            handled = true;
        }
        else if (msg == ShowMessage && ShowMessage != 0)
        {
            ShowRequested?.Invoke();
            handled = true;
        }
        else if (msg == TaskbarCreatedMessage && TaskbarCreatedMessage != 0)
        {
            // Проводник перезапустился — значок нужно добавить заново
            _iconAdded = false;
            AddTrayIcon();
        }
        return IntPtr.Zero;
    }

    /// <summary>Положение курсора в единицах WPF (с учётом масштаба экрана).</summary>
    private Point CursorPosition()
    {
        GetCursorPos(out var p);
        var point = new Point(p.X, p.Y);
        return _window?.CompositionTarget is { } target ? target.TransformFromDevice.Transform(point) : point;
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    public void Dispose()
    {
        UnregisterQuickAddHotkey();
        if (_iconAdded && _window != null)
        {
            var data = NewData(0);
            Shell_NotifyIconW(NIM_DELETE, ref data); // иначе «призрак» значка остаётся до наведения мыши
            _iconAdded = false;
        }
        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
        _window?.RemoveHook(WndProc);
        _window?.Dispose();
        _window = null;
    }
}
