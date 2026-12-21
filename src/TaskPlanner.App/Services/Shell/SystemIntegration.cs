using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using TaskPlanner.App.ViewModels;
using TaskPlanner.App.Views;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.Services.Shell;

/// <summary>
/// Системная интеграция (ФТ-3): значок в трее и фоновый режим (1.14), автозапуск (1.15),
/// глобальное сочетание и окно быстрого добавления (1.16), уведомления о сроках (1.17).
/// </summary>
public sealed class SystemIntegration : IDisposable
{
    /// <summary>Давно просроченные задачи не напоминают по отдельности — только сводкой при запуске.</summary>
    private static readonly TimeSpan OverdueWindow = TimeSpan.FromHours(2);

    private readonly AppPreferencesStore _store;
    private readonly TaskService _tasks;
    private readonly IClock _clock;
    private readonly Func<QuickAddViewModel> _quickAddFactory;
    private readonly ShellHost _shell = new();
    private readonly HashSet<string> _shownReminders = [];

    private Window? _main;
    private QuickAddWindow? _quickAdd;
    private ContextMenu? _menu;
    private MenuItem? _quickAddMenuItem;
    private DispatcherTimer? _timer;
    private Guid? _notificationTask;
    private bool _exiting;
    private bool _checking;
    private bool _summaryShown;

    public SystemIntegration(AppPreferencesStore store, TaskService tasks, IClock clock,
        Func<QuickAddViewModel> quickAddFactory)
    {
        _store = store;
        _tasks = tasks;
        _clock = clock;
        _quickAddFactory = quickAddFactory;
        Preferences = store.Load();
    }

    public AppPreferences Preferences { get; private set; }

    /// <summary>Настройки учёта времени и фокуса в виде, понятном ядру.</summary>
    public TaskPlanner.Core.Monitoring.MonitoringSettings Monitoring => Preferences.ToMonitoringSettings();

    /// <summary>Глобальное сочетание сейчас действует (не занято другой программой).</summary>
    public bool IsHotkeyActive => _shell.IsHotkeyRegistered;

    /// <summary>Щелчок по уведомлению о задаче — открыть её карточку.</summary>
    public event Action<Guid>? OpenTaskRequested;

    /// <summary>Задачи изменились вне главного окна (быстрое добавление) — обновить открытый раздел.</summary>
    public event Action? TasksChanged;

    public void Start(Window main, bool startHidden)
    {
        _main = main;
        _shell.Start(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"), "Планировщик задач");
        _shell.TrayClicked += ShowMainWindow;
        _shell.ShowRequested += ShowMainWindow;
        _shell.TrayMenuRequested += ShowTrayMenu;
        _shell.BalloonClicked += OnNotificationClicked;
        _shell.HotkeyPressed += ShowQuickAdd;
        main.Closing += OnMainWindowClosing;

        BuildTrayMenu();
        ApplyHotkey();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _timer.Tick += async (_, _) => await CheckDeadlinesAsync();
        _timer.Start();
        // Первая проверка — чуть позже запуска, когда окно уже на экране
        var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        first.Tick += async (_, _) =>
        {
            first.Stop();
            await CheckDeadlinesAsync();
        };
        first.Start();

        if (startHidden)
            ShowNotification("Планировщик запущен", "Программа работает в фоне. Откройте её щелчком по значку.", null);
        else
            main.Show();
    }

    // ---------- Окно и трей ----------

    public void ShowMainWindow()
    {
        if (_main == null)
            return;
        _main.Show();
        if (_main.WindowState == WindowState.Minimized)
            _main.WindowState = WindowState.Normal;
        _main.Activate();
        // Надёжно поднять окно поверх остальных, не оставляя его «всегда сверху»
        _main.Topmost = true;
        _main.Topmost = false;
        _main.Focus();
    }

    public void ExitApplication()
    {
        _exiting = true;
        Application.Current.Shutdown();
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting || !Preferences.CloseToTray)
        {
            _exiting = true;
            return;
        }
        e.Cancel = true;
        _main?.Hide();
        if (!Preferences.TrayHintShown)
        {
            ShowNotification("Планировщик работает в фоне",
                "Напоминания о сроках продолжат приходить. Выход — через меню значка в трее.", null);
            UpdatePreferences(Preferences with { TrayHintShown = true });
        }
    }

    private void BuildTrayMenu()
    {
        _menu = new ContextMenu();
        var open = new MenuItem { Header = "Открыть планировщик", FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => ShowMainWindow();
        _quickAddMenuItem = new MenuItem { Header = "Быстро добавить задачу" };
        _quickAddMenuItem.Click += (_, _) => ShowQuickAdd();
        var exit = new MenuItem { Header = "Выход" };
        exit.Click += (_, _) => ExitApplication();

        _menu.Items.Add(open);
        _menu.Items.Add(_quickAddMenuItem);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(exit);
        _menu.Opened += (_, _) => ShellHost.ActivatePopup(_menu);
    }

    private void ShowTrayMenu(Point position)
    {
        if (_menu == null)
            return;
        _menu.Placement = PlacementMode.AbsolutePoint;
        _menu.HorizontalOffset = position.X;
        _menu.VerticalOffset = position.Y;
        _menu.IsOpen = true;
    }

    // ---------- Быстрое добавление ----------

    public void ShowQuickAdd()
    {
        if (_quickAdd != null)
        {
            _quickAdd.Activate();
            return;
        }
        var vm = _quickAddFactory();
        vm.Saved += _ => TasksChanged?.Invoke();
        _quickAdd = new QuickAddWindow(vm);
        _quickAdd.Closed += (_, _) => _quickAdd = null;
        _quickAdd.Show();
    }

    // ---------- Настройки ----------

    public void UpdatePreferences(AppPreferences preferences)
    {
        var hotkeyChanged = preferences.QuickAddHotkey != Preferences.QuickAddHotkey
                            || preferences.QuickAddHotkeyEnabled != Preferences.QuickAddHotkeyEnabled;
        Preferences = preferences;
        _store.Save(preferences);
        if (hotkeyChanged)
            ApplyHotkey();
    }

    private void ApplyHotkey()
    {
        if (Preferences.QuickAddHotkeyEnabled && Hotkey.TryParse(Preferences.QuickAddHotkey, out var hotkey))
            _shell.RegisterQuickAddHotkey(hotkey);
        else
            _shell.UnregisterQuickAddHotkey();

        if (_quickAddMenuItem != null)
            _quickAddMenuItem.InputGestureText = IsHotkeyActive ? Preferences.QuickAddHotkey : string.Empty;
    }

    /// <summary>Пока пользователь вводит новое сочетание, старое не должно перехватываться системой.</summary>
    public void SuspendHotkey() => _shell.UnregisterQuickAddHotkey();

    public void ResumeHotkey() => ApplyHotkey();

    public static bool IsAutostartEnabled => Autostart.IsEnabled();

    public static void SetAutostart(bool enabled) => Autostart.Set(enabled);

    // ---------- Уведомления ----------

    public void ShowNotification(string title, string text, Guid? taskId)
    {
        _notificationTask = taskId;
        _shell.ShowNotification(title, text);
    }

    private void OnNotificationClicked()
    {
        ShowMainWindow();
        if (_notificationTask is { } id)
            OpenTaskRequested?.Invoke(id);
    }

    /// <summary>Раз в минуту: задачи, срок которых скоро наступит или только что прошёл.</summary>
    private async Task CheckDeadlinesAsync()
    {
        if (_checking || !Preferences.DeadlineNotifications)
            return;
        _checking = true;
        try
        {
            var now = _clock.Now;
            var tasks = await _tasks.SearchAsync(TaskFilter.All);
            var reminders = DeadlineReminders.Select(tasks, now,
                TimeSpan.FromMinutes(Math.Max(0, Preferences.ReminderLeadMin)), OverdueWindow, _shownReminders);
            foreach (var r in reminders)
                _shownReminders.Add(r.Key);

            if (reminders.Count == 1)
            {
                var (title, text) = DeadlineReminders.Format(reminders[0], now);
                ShowNotification(title, text, reminders[0].TaskId);
            }
            else if (reminders.Count > 1)
            {
                var lines = reminders.Take(4).Select(r =>
                    (r.Kind == ReminderKind.Overdue ? "срок истёк: " : "скоро срок: ") + r.Title);
                var more = reminders.Count > 4 ? $"\n…и ещё {reminders.Count - 4}" : string.Empty;
                ShowNotification($"Сроки задач: {reminders.Count}", string.Join("\n", lines) + more, null);
            }
            else if (!_summaryShown && DeadlineReminders.CountLongOverdue(tasks, now, OverdueWindow) is var n and > 0)
            {
                ShowNotification("Есть просроченные задачи",
                    $"Просрочено задач: {n}. Откройте «Задачи», чтобы выполнить их или перенести срок.", null);
            }
            _summaryShown = true;
        }
        catch
        {
            // База временно недоступна — попробуем в следующую минуту, без окон с ошибками
        }
        finally
        {
            _checking = false;
        }
    }

    public void Dispose()
    {
        _timer?.Stop();
        _shell.Dispose();
    }
}
