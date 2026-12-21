using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Planning;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.ViewModels;

/// <summary>Строка плана дня: работа над задачей или занятое время.</summary>
public sealed class AgendaRow(AgendaEntry entry, TimeZoneInfo zone, DateTimeOffset now, string? blockedBy)
{
    public AgendaEntry Entry { get; } = entry;
    public Guid? TaskId => Entry.TaskId;
    public Guid? SlotId => Entry.SlotId;
    public string Title => Entry.Title;
    public string TimeText { get; } =
        $"{TimeZoneInfo.ConvertTime(entry.Start, zone):HH:mm}–{TimeZoneInfo.ConvertTime(entry.End, zone):HH:mm}";
    public bool IsBusy => Entry.Kind == AgendaKind.Busy;
    public bool IsFixed => Entry.IsFixed;
    public bool IsDone => Entry.IsDone;
    public bool IsNow { get; } = entry.Start <= now && now < entry.End;
    public bool IsPast { get; } = entry.End <= now;

    /// <summary>Метка справа от названия: «Занято» для событий, «Закреплено» для закреплённых слотов.</summary>
    public string Label => IsBusy ? "Занято" : IsFixed ? "Закреплено" : string.Empty;

    public string BlockedByText { get; } = blockedBy ?? string.Empty;
}

/// <summary>
/// Раздел «Сегодня» (ФТ-4, макет — рис. 3 отчёта): план дня по интервалам с метками «Занято» / «Закреплено»,
/// предупреждения планировщика и карточка выбранной задачи. При входе в раздел план перестраивается.
/// </summary>
public partial class TodayViewModel : PageViewModel
{
    private readonly PlanService planner;
    private readonly TaskService tasks;
    private readonly DependencyService dependencies;
    private readonly IDialogService dialogs;
    private readonly IClock clock;

    public TodayViewModel(PlanService planner, TaskService tasks, DependencyService dependencies,
        SessionViewModel session, IDialogService dialogs, IClock clock)
    {
        this.planner = planner;
        this.tasks = tasks;
        this.dependencies = dependencies;
        this.dialogs = dialogs;
        this.clock = clock;
        Session = session;
        Session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionViewModel.IsActive))
                StartWorkCommand.NotifyCanExecuteChanged();
        };
    }

    public override string Title => "Сегодня";
    public override string Icon => "\uE823";

    public SessionViewModel Session { get; }

    public ObservableCollection<AgendaRow> Agenda { get; } = [];
    public ObservableCollection<string> Warnings { get; } = [];

    [ObservableProperty] private string _header = string.Empty;
    [ObservableProperty] private string _strategyText = string.Empty;
    [ObservableProperty] private string _emptyText = string.Empty;
    [ObservableProperty] private DateOnly _day;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinButtonText), nameof(CanPin))]
    [NotifyCanExecuteChangedFor(nameof(TogglePinCommand))]
    private AgendaRow? _selectedEntry;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(CompleteCommand), nameof(StartWorkCommand))]
    private TaskRow? _selectedTask;

    public bool HasSelection => SelectedTask is { IsDone: false };
    public bool HasWarnings => Warnings.Count > 0;
    public bool CanPin => SelectedEntry is { SlotId: not null, IsDone: false };
    public string PinButtonText => SelectedEntry is { IsFixed: true } ? "Открепить время" : "Закрепить время";

    private bool _initialized;

    public override async Task ActivateAsync()
    {
        if (!_initialized)
        {
            Day = DateOnly.FromDateTime(clock.Now.Date);
            _initialized = true;
        }
        await ReplanAsync();
    }

    partial void OnSelectedEntryChanged(AgendaRow? value) => _ = LoadCardAsync(value);

    [RelayCommand]
    private async Task ReplanAsync()
    {
        try
        {
            var result = await planner.ReplanAsync();
            Warnings.Clear();
            foreach (var w in result.Warnings)
                Warnings.Add(w.Message);
            OnPropertyChanged(nameof(HasWarnings));
            StrategyText = "Стратегия: " + PlanningStrategies.Title(result.Strategy);
        }
        catch (Exception ex)
        {
            dialogs.ShowError("Не удалось построить план: " + ex.GetBaseException().Message);
        }
        await LoadDayAsync();
    }

    [RelayCommand]
    private Task PreviousDayAsync()
    {
        Day = Day.AddDays(-1);
        return LoadDayAsync();
    }

    [RelayCommand]
    private Task NextDayAsync()
    {
        Day = Day.AddDays(1);
        return LoadDayAsync();
    }

    [RelayCommand]
    private Task TodayAsync()
    {
        Day = DateOnly.FromDateTime(clock.Now.Date);
        return LoadDayAsync();
    }

    /// <summary>«Начать работу»: таймер сессии и запуск окружения задачи (ФТ-8).</summary>
    [RelayCommand(CanExecute = nameof(CanStartWork))]
    private async Task StartWorkAsync()
    {
        if (SelectedTask is { } row)
            await Session.StartAsync(row.Id);
    }

    private bool CanStartWork() => HasSelection && Session.CanStart;

    // ------------------------------------------------------------ режим «что если» (2.11)

    public IReadOnlyList<Option<PlanningStrategyKind>> WhatIfStrategies { get; } =
        Enum.GetValues<PlanningStrategyKind>().Select(k => new Option<PlanningStrategyKind>(k, PlanningStrategies.Title(k))).ToList();

    public ObservableCollection<string> WhatIfChanges { get; } = [];

    [ObservableProperty] private bool _isWhatIfOpen;
    [ObservableProperty] private Option<PlanningStrategyKind>? _whatIfStrategy;
    [ObservableProperty] private bool _whatIfAddTask;
    [ObservableProperty] private string _whatIfTitle = string.Empty;
    [ObservableProperty] private string _whatIfEstimate = "60";
    [ObservableProperty] private DateTime? _whatIfDueDate;
    [ObservableProperty] private string _whatIfDueTime = "18:00";
    [ObservableProperty] private Option<Core.Entities.TaskPriority>? _whatIfPriority = Options.Priorities[2];
    [ObservableProperty] private string? _whatIfSummary;
    [ObservableProperty] private string? _whatIfExtra;
    [ObservableProperty] private string? _whatIfError;

    [RelayCommand]
    private async Task ToggleWhatIfAsync()
    {
        IsWhatIfOpen = !IsWhatIfOpen;
        if (IsWhatIfOpen && WhatIfStrategy == null)
        {
            var current = (await planner.GetSettingsAsync()).Strategy;
            WhatIfStrategy = WhatIfStrategies.First(o => o.Value == current);
        }
    }

    /// <summary>Посчитать план по сценарию и сравнить с текущим — без сохранения.</summary>
    [RelayCommand]
    private async Task RunWhatIfAsync()
    {
        WhatIfError = null;
        HypotheticalTask? extra = null;
        if (WhatIfAddTask)
        {
            if (!int.TryParse(WhatIfEstimate.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var estimate))
            {
                WhatIfError = "Оценку укажите целым числом минут.";
                return;
            }
            DateTimeOffset? due = null;
            if (WhatIfDueDate is { } date)
            {
                if (!TimeOnly.TryParseExact(WhatIfDueTime.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var time))
                {
                    WhatIfError = "Время срока укажите в формате ЧЧ:ММ.";
                    return;
                }
                due = new DateTimeOffset(DateOnly.FromDateTime(date).ToDateTime(time, DateTimeKind.Local));
            }
            extra = new HypotheticalTask(WhatIfTitle, estimate, due, WhatIfPriority?.Value ?? Core.Entities.TaskPriority.Normal);
        }

        try
        {
            var cmp = await planner.PreviewAsync(new WhatIfScenario(WhatIfStrategy?.Value, extra));
            WhatIfSummary = cmp.Summary;
            WhatIfExtra = cmp.ExtraTaskSummary;
            WhatIfChanges.Clear();
            foreach (var c in cmp.Changes.Take(30))
                WhatIfChanges.Add(c.Description);
            if (cmp.Changes.Count == 0)
                WhatIfChanges.Add("Окончание существующих задач не меняется.");
        }
        catch (ValidationException ex)
        {
            WhatIfError = ex.Message;
        }
        catch (Exception ex)
        {
            dialogs.ShowError("Не удалось посчитать сценарий: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>Сделать выбранную в сценарии стратегию основной и перестроить план.</summary>
    [RelayCommand]
    private async Task ApplyWhatIfStrategyAsync()
    {
        if (WhatIfStrategy is not { } strategy)
            return;
        try
        {
            var settings = await planner.GetSettingsAsync();
            await planner.SaveSettingsAsync(settings with { Strategy = strategy.Value });
            await ReplanAsync();
            await RunWhatIfAsync();
        }
        catch (Exception ex)
        {
            dialogs.ShowError(ex.GetBaseException().Message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task CompleteAsync()
    {
        if (SelectedTask is not { } row)
            return;
        try
        {
            await tasks.CompleteAsync(row.Id);
            SelectedEntry = null;
            await ReplanAsync();
        }
        catch (Exception ex)
        {
            dialogs.ShowError(ex.GetBaseException().Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanPin))]
    private async Task TogglePinAsync()
    {
        if (SelectedEntry is not { SlotId: { } slotId } entry)
            return;
        try
        {
            await planner.SetFixedAsync(slotId, !entry.IsFixed);
            await ReplanAsync();
        }
        catch (Exception ex)
        {
            dialogs.ShowError(ex.GetBaseException().Message);
        }
    }

    private async Task LoadDayAsync()
    {
        var now = clock.Now;
        var today = DateOnly.FromDateTime(now.Date);
        Header = Day == today ? $"План на сегодня, {Day:d MMMM}"
            : Day == today.AddDays(1) ? $"План на завтра, {Day:d MMMM}"
            : $"План на {Day:dddd, d MMMM}";

        var selectedSlot = SelectedEntry?.SlotId;
        try
        {
            var entries = await planner.GetAgendaAsync(Day);
            var blockers = await dependencies.GetBlockersAsync();
            Agenda.Clear();
            foreach (var e in entries)
            {
                var blockedBy = e.TaskId is { } id && blockers.TryGetValue(id, out var b) ? string.Join(", ", b) : null;
                Agenda.Add(new AgendaRow(e, planner.TimeZone, now, blockedBy));
            }
            EmptyText = Agenda.Count == 0 ? "На этот день ничего не запланировано." : string.Empty;
            SelectedEntry = Agenda.FirstOrDefault(r => r.SlotId != null && r.SlotId == selectedSlot)
                            ?? Agenda.FirstOrDefault(r => r.IsNow && !r.IsBusy)
                            ?? Agenda.FirstOrDefault(r => !r.IsBusy && !r.IsPast);
        }
        catch (Exception ex)
        {
            dialogs.ShowError("Не удалось загрузить план дня: " + ex.GetBaseException().Message);
        }
    }

    private async Task LoadCardAsync(AgendaRow? row)
    {
        if (row?.TaskId is not { } id)
        {
            SelectedTask = null;
            return;
        }
        var task = await tasks.GetAsync(id);
        if (SelectedEntry != row)
            return;
        SelectedTask = task == null ? null : new TaskRow(task, null, clock.Now);
    }
}
