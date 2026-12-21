using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.App.Services.Shell;
using TaskPlanner.Core.Planning;

namespace TaskPlanner.App.ViewModels;

/// <summary>Строка рабочего графика — один день недели.</summary>
public partial class WorkDayRow : ObservableObject
{
    public WorkDayRow(DayOfWeek day, WorkDay? w)
    {
        Day = day;
        _isWorking = w != null;
        _start = Format(w?.Start ?? new TimeOnly(9, 0));
        _end = Format(w?.End ?? new TimeOnly(18, 0));
        _breakStart = w?.BreakStart is { } bs ? Format(bs) : string.Empty;
        _breakEnd = w?.BreakEnd is { } be ? Format(be) : string.Empty;
    }

    public DayOfWeek Day { get; }
    public string Name => DayNames.Full(Day);

    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private string _start;
    [ObservableProperty] private string _end;
    [ObservableProperty] private string _breakStart;
    [ObservableProperty] private string _breakEnd;

    private static string Format(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>
/// Раздел «Настройки»: рабочий график и параметры планировщика (ФТ-4, кнопка «Сохранить»)
/// и поведение в Windows (ФТ-3: автозапуск, трей, сочетание клавиш, уведомления — применяются сразу).
/// Тема и резервное копирование — пункты 1.21 и 1.11 плана.
/// </summary>
public partial class SettingsViewModel(PlanService planner, IDialogService dialogs, SystemIntegration system) : PageViewModel
{
    public override string Title => "Настройки";

    // ---------- Система (ФТ-3) ----------

    public IReadOnlyList<Option<int>> ReminderLeads { get; } =
    [
        new(0, "когда срок наступил"),
        new(5, "за 5 минут"),
        new(10, "за 10 минут"),
        new(15, "за 15 минут"),
        new(30, "за 30 минут"),
        new(60, "за 1 час")
    ];

    [ObservableProperty] private bool _autostart;
    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private bool _hotkeyEnabled;
    [ObservableProperty] private string _hotkeyText = Hotkey.Default;
    [ObservableProperty] private string? _hotkeyStatus;
    [ObservableProperty] private bool _hotkeyFailed;
    [ObservableProperty] private bool _notifications;
    [ObservableProperty] private Option<int>? _reminderLead;
    [ObservableProperty] private string? _systemError;

    private bool _fillingSystem;

    private void FillSystem()
    {
        _fillingSystem = true;
        try
        {
            var p = system.Preferences;
            Autostart = SystemIntegration.IsAutostartEnabled;
            CloseToTray = p.CloseToTray;
            HotkeyEnabled = p.QuickAddHotkeyEnabled;
            HotkeyText = p.QuickAddHotkey;
            Notifications = p.DeadlineNotifications;
            ReminderLead = ReminderLeads.FirstOrDefault(o => o.Value == p.ReminderLeadMin)
                           ?? new Option<int>(p.ReminderLeadMin, $"за {p.ReminderLeadMin} мин");
            SystemError = null;
        }
        finally
        {
            _fillingSystem = false;
        }
        RefreshHotkeyStatus();
    }

    partial void OnAutostartChanged(bool value)
    {
        if (_fillingSystem)
            return;
        try
        {
            SystemIntegration.SetAutostart(value);
            SystemError = null;
        }
        catch (Exception ex)
        {
            SystemError = "Не удалось изменить автозапуск: " + ex.GetBaseException().Message;
            _fillingSystem = true;
            Autostart = !value;
            _fillingSystem = false;
        }
    }

    partial void OnCloseToTrayChanged(bool value) => UpdateSystem(p => p with { CloseToTray = value });

    partial void OnHotkeyEnabledChanged(bool value)
    {
        UpdateSystem(p => p with { QuickAddHotkeyEnabled = value });
        RefreshHotkeyStatus();
    }

    partial void OnHotkeyTextChanged(string value)
    {
        if (_fillingSystem)
            return;
        if (!Hotkey.TryParse(value, out var hotkey))
        {
            HotkeyFailed = true;
            HotkeyStatus = "Нужно сочетание с Ctrl, Alt или Win, например Ctrl+Alt+N.";
            return;
        }
        UpdateSystem(p => p with { QuickAddHotkey = hotkey.ToString() });
        RefreshHotkeyStatus();
    }

    partial void OnNotificationsChanged(bool value) => UpdateSystem(p => p with { DeadlineNotifications = value });

    partial void OnReminderLeadChanged(Option<int>? value)
    {
        if (value != null)
            UpdateSystem(p => p with { ReminderLeadMin = value.Value });
    }

    private void UpdateSystem(Func<AppPreferences, AppPreferences> change)
    {
        if (_fillingSystem)
            return;
        try
        {
            system.UpdatePreferences(change(system.Preferences));
            SystemError = null;
        }
        catch (Exception ex)
        {
            SystemError = "Не удалось сохранить настройку: " + ex.GetBaseException().Message;
        }
    }

    private void RefreshHotkeyStatus()
    {
        if (!HotkeyEnabled)
        {
            HotkeyFailed = false;
            HotkeyStatus = "Сочетание выключено. Быстрое добавление доступно из меню значка в трее.";
        }
        else if (system.IsHotkeyActive)
        {
            HotkeyFailed = false;
            HotkeyStatus = $"Работает в любой программе: нажмите {HotkeyText}.";
        }
        else
        {
            HotkeyFailed = true;
            HotkeyStatus = $"Сочетание {HotkeyText} уже занято другой программой — выберите другое.";
        }
    }

    /// <summary>Поле сочетания получило фокус — старое сочетание временно отключается, чтобы его можно было нажать.</summary>
    public void BeginHotkeyCapture() => system.SuspendHotkey();

    public void EndHotkeyCapture()
    {
        system.ResumeHotkey();
        RefreshHotkeyStatus();
    }

    [RelayCommand]
    private void TestNotification() =>
        system.ShowNotification("Так выглядит напоминание", "Срок через 15 мин: пример задачи", null);

    [RelayCommand]
    private void OpenQuickAdd() => system.ShowQuickAdd();

    public ObservableCollection<WorkDayRow> Days { get; } = [];

    public IReadOnlyList<Option<PlanningStrategyKind>> Strategies { get; } =
        Enum.GetValues<PlanningStrategyKind>().Select(k => new Option<PlanningStrategyKind>(k, PlanningStrategies.Title(k))).ToList();

    [ObservableProperty] private Option<PlanningStrategyKind>? _strategy;
    [ObservableProperty] private string _horizonDays = string.Empty;
    [ObservableProperty] private string _minChunkMin = string.Empty;
    [ObservableProperty] private string _defaultEstimateMin = string.Empty;
    [ObservableProperty] private string _urgentWithinHours = string.Empty;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _status;

    private PlannerSettings _loaded = new();

    public override async Task ActivateAsync()
    {
        FillSystem();
        try
        {
            Fill(await planner.GetSettingsAsync());
        }
        catch (Exception ex)
        {
            dialogs.ShowError("Не удалось загрузить настройки: " + ex.GetBaseException().Message);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        Status = null;
        if (!TryBuild(out var settings))
            return;
        try
        {
            await planner.SaveSettingsAsync(settings);
            _loaded = settings;
            Error = null;
            Status = "Сохранено. План перестроится при следующем открытии раздела «Сегодня».";
        }
        catch (Core.Services.ValidationException ex)
        {
            Error = ex.Message;
        }
        catch (Exception ex)
        {
            dialogs.ShowError("Не удалось сохранить настройки: " + ex.GetBaseException().Message);
        }
    }

    [RelayCommand]
    private void Reset()
    {
        Fill(new PlannerSettings());
        Status = "Значения по умолчанию подставлены. Нажмите «Сохранить», чтобы применить.";
    }

    [RelayCommand]
    private void Revert()
    {
        Fill(_loaded);
        Status = null;
    }

    private void Fill(PlannerSettings s)
    {
        _loaded = s;
        Days.Clear();
        foreach (var d in DayNames.Week)
            Days.Add(new WorkDayRow(d, s.Schedule.Days.GetValueOrDefault(d)));
        Strategy = Strategies.First(o => o.Value == s.Strategy);
        HorizonDays = s.HorizonDays.ToString(CultureInfo.InvariantCulture);
        MinChunkMin = s.MinChunkMin.ToString(CultureInfo.InvariantCulture);
        DefaultEstimateMin = s.DefaultEstimateMin.ToString(CultureInfo.InvariantCulture);
        UrgentWithinHours = s.UrgentWithinHours.ToString(CultureInfo.InvariantCulture);
        Error = null;
    }

    private bool TryBuild(out PlannerSettings settings)
    {
        settings = _loaded;
        var days = new Dictionary<DayOfWeek, WorkDay>();
        foreach (var row in Days.Where(r => r.IsWorking))
        {
            if (!TryTime(row.Start, out var start) || !TryTime(row.End, out var end))
                return Fail($"{row.Name}: время укажите в формате ЧЧ:ММ.");

            TimeOnly? bs = null, be = null;
            if (!string.IsNullOrWhiteSpace(row.BreakStart) || !string.IsNullOrWhiteSpace(row.BreakEnd))
            {
                if (!TryTime(row.BreakStart, out var b1) || !TryTime(row.BreakEnd, out var b2))
                    return Fail($"{row.Name}: перерыв укажите в формате ЧЧ:ММ или оставьте оба поля пустыми.");
                bs = b1;
                be = b2;
            }
            days[row.Day] = new WorkDay(start, end, bs, be);
        }
        if (days.Count == 0)
            return Fail("Отметьте хотя бы один рабочий день.");

        if (!TryInt(HorizonDays, out var horizon) || !TryInt(MinChunkMin, out var chunk) ||
            !TryInt(DefaultEstimateMin, out var estimate) || !TryInt(UrgentWithinHours, out var urgent))
            return Fail("Числовые параметры укажите целыми числами.");

        settings = _loaded with
        {
            Strategy = Strategy?.Value ?? PlanningStrategyKind.EarliestDeadline,
            HorizonDays = horizon,
            MinChunkMin = chunk,
            DefaultEstimateMin = estimate,
            UrgentWithinHours = urgent,
            Schedule = new WorkSchedule { Days = days }
        };
        if (settings.Validate() is { } error)
            return Fail(error);
        Error = null;
        return true;
    }

    private bool Fail(string message)
    {
        Error = message;
        return false;
    }

    private static bool TryTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private static bool TryInt(string text, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
