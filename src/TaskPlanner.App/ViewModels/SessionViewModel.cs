using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.App.Services.Monitoring;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Monitoring;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.ViewModels;

/// <summary>
/// Панель активной сессии (ФТ-8): таймер, задача, окружение, «Завершить работу»,
/// состояние режима фокуса (ФТ-10) и учёт времени по активным программам (ФТ-11).
/// Видна в любом разделе, пока идёт работа над задачей.
/// </summary>
public partial class SessionViewModel : ObservableObject
{
    private readonly WorkSessionService _sessions;
    private readonly TaskService _tasks;
    private readonly IDialogService _dialogs;
    private readonly MonitoringHost _monitoring;
    private readonly IClock _clock;
    private readonly DispatcherTimer _timer;

    public SessionViewModel(WorkSessionService sessions, TaskService tasks, IDialogService dialogs,
        MonitoringHost monitoring, IClock clock)
    {
        _sessions = sessions;
        _tasks = tasks;
        _dialogs = dialogs;
        _monitoring = monitoring;
        _clock = clock;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();
        _sessions.ActiveChanged += Refresh;
        _sessions.FocusChanged += _ => Tick();
        Refresh();
    }

    // ---------- Режим фокуса и учёт времени ----------

    [ObservableProperty] private bool _isFocusOn;
    [ObservableProperty] private string _focusText = string.Empty;
    [ObservableProperty] private string _activityText = string.Empty;

    private void Tick()
    {
        ElapsedText = Format(_sessions.Elapsed);
        var active = _sessions.Active;
        var now = _clock.Now;

        if (active?.Focus is { } focus)
        {
            IsFocusOn = true;
            var left = focus.Remaining(now) is { } r
                ? $"осталось {(r.TotalHours >= 1 ? Format(r) : Format(r)[3..])}"
                : "до конца работы";
            FocusText = $"Фокус · {left}" + (focus.BlockedCount > 0 ? $" · убрано отвлечений: {focus.BlockedCount}" : string.Empty);
        }
        else
        {
            IsFocusOn = false;
            FocusText = string.Empty;
        }

        if (active?.Tracker is { } tracker && tracker.Intervals.Count > 0)
        {
            var stats = tracker.Stats(now.ToUniversalTime());
            ActivityText = $"· активно {Short(stats.Active)}" +
                           (stats.Distraction > TimeSpan.Zero ? $" · отвлечения {stats.DistractionShare:P0}" : string.Empty) +
                           (stats.Idle > TimeSpan.Zero ? $" · без активности {Short(stats.Idle)}" : string.Empty);
        }
        else
        {
            ActivityText = string.Empty;
        }
    }

    /// <summary>Включить фокус: параметр — минуты, «0» — до конца работы.</summary>
    [RelayCommand]
    private async Task StartFocusAsync(string? minutes)
    {
        var m = int.TryParse(minutes, out var v) ? v : 0;
        try
        {
            await _monitoring.StartFocusAsync(m > 0 ? TimeSpan.FromMinutes(m) : null);
        }
        catch (ValidationException ex)
        {
            _dialogs.ShowInfo(ex.Message);
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось включить режим фокуса: " + ex.GetBaseException().Message);
        }
        Tick();
    }

    /// <summary>Выключить фокус раньше времени — попадёт в статистику как досрочное отключение.</summary>
    [RelayCommand]
    private async Task StopFocusAsync()
    {
        if (_sessions.Active?.Focus is not { } focus)
            return;
        var left = focus.Remaining(_clock.Now);
        if (left is { } l && l > TimeSpan.Zero &&
            !_dialogs.Confirm($"До конца фокуса осталось {Short(l)}. Выключить режим досрочно?\n\n" +
                              "Досрочное отключение учитывается в статистике раздела «Аналитика».", "Режим фокуса"))
            return;
        try
        {
            await _sessions.StopFocusAsync();
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось выключить режим фокуса: " + ex.GetBaseException().Message);
        }
        Tick();
    }

    private static string Short(TimeSpan t) =>
        t.TotalMinutes < 1 ? "<1 мин" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} ч {t.Minutes} мин" : $"{(int)t.TotalMinutes} мин";

    /// <summary>Работа начата или завершена — разделам стоит обновиться.</summary>
    public event Action? SessionChanged;

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private string _taskTitle = string.Empty;
    [ObservableProperty] private string _details = string.Empty;
    [ObservableProperty] private string _elapsedText = "00:00:00";

    public bool CanStart => !IsActive;

    partial void OnIsActiveChanged(bool value) => OnPropertyChanged(nameof(CanStart));

    /// <summary>«Начать работу» над задачей: таймер + запуск окружения.</summary>
    public async Task StartAsync(Guid taskId)
    {
        try
        {
            var active = await _sessions.StartAsync(taskId);
            var failed = active.Report.Where(r => r.Outcome.Status == LaunchStatus.Failed).ToList();
            if (failed.Count > 0)
                _dialogs.ShowInfo(
                    "Работа начата, но не всё удалось открыть:\n\n" +
                    string.Join("\n", failed.Select(f => $"• {f.Resource.Target} — {f.Outcome.Error}")) +
                    "\n\nПроверьте пути в разделе «Окружения».",
                    "Окружение открыто не полностью");
            SessionChanged?.Invoke();
        }
        catch (ValidationException ex)
        {
            _dialogs.ShowInfo(ex.Message);
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось начать работу: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// «Завершить работу»: остановить таймер, по желанию закрыть свои программы
    /// (упрямые — только после подтверждения), предложить отметить задачу выполненной.
    /// </summary>
    [RelayCommand]
    private async Task EndAsync()
    {
        if (_sessions.Active is not { } active)
            return;

        var closePrograms = false;
        var alive = active.OwnProcesses.Count;
        if (alive > 0)
        {
            var answer = _dialogs.AskYesNoCancel(
                $"Закрыть программы, открытые для задачи «{active.Task.Title}» ({alive})?\n\n" +
                "Да — закрыть (программы могут спросить о сохранении).\nНет — оставить открытыми.\n" +
                "Программы, открытые вами раньше, не трогаются.",
                "Завершить работу");
            if (answer == null)
                return;
            closePrograms = answer.Value;
        }

        try
        {
            var result = await _sessions.EndAsync(closePrograms);

            if (result.StillRunning.Count > 0 &&
                _dialogs.Confirm(
                    "Не закрылись сами:\n\n" + string.Join("\n", result.StillRunning.Select(p => "• " + p.DisplayName)) +
                    "\n\nЗавершить их принудительно? Несохранённые данные в них будут потеряны.",
                    "Программы не закрылись"))
                _sessions.ForceClose(result.StillRunning);

            var summary = result.Activity is { } a && a.Active + a.Idle > TimeSpan.Zero
                ? $"\nАктивная работа: {Short(a.Active)}" +
                  (a.Idle > TimeSpan.Zero ? $", без активности: {Short(a.Idle)} (не учитывается)" : string.Empty) +
                  (a.Distraction > TimeSpan.Zero
                      ? $"\nВ посторонних программах: {a.DistractionShare:P0} ({string.Join(", ", a.TopDistractions.Take(3).Select(d => $"{MonitoringHost.Display(d.Process)} — {Short(d.Time)}"))})"
                      : string.Empty)
                : string.Empty;
            if (_dialogs.Confirm($"Работа заняла {Format(result.Duration)}.{summary}\n\nОтметить задачу «{active.Task.Title}» выполненной?",
                    "Работа завершена"))
                await _tasks.CompleteAsync(active.Task.Id);
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось завершить работу: " + ex.GetBaseException().Message);
        }
        SessionChanged?.Invoke();
    }

    private void Refresh()
    {
        if (_sessions.Active is { } a)
        {
            IsActive = true;
            TaskTitle = a.Task.Title;
            var parts = new List<string> { $"с {a.StartedAt.ToLocalTime():HH:mm}" };
            if (a.EnvironmentName != null)
                parts.Add($"окружение «{a.EnvironmentName}»");
            var opened = a.Report.Count(r => r.Outcome.Status != LaunchStatus.Failed);
            if (a.Report.Count > 0)
                parts.Add($"открыто {opened} из {a.Report.Count}");
            if (a.IsRecovered)
                parts.Add("восстановлена после перезапуска");
            Details = string.Join(" · ", parts);
            Tick();
            _timer.Start();
        }
        else
        {
            IsActive = false;
            _timer.Stop();
            Tick();
        }
    }

    internal static string Format(TimeSpan t) =>
        t < TimeSpan.Zero ? "00:00:00" : $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
}
