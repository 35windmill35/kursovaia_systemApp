using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.ViewModels;

/// <summary>
/// Панель активной сессии (ФТ-8): таймер, задача, окружение, «Завершить работу».
/// Видна в любом разделе, пока идёт работа над задачей.
/// </summary>
public partial class SessionViewModel : ObservableObject
{
    private readonly WorkSessionService _sessions;
    private readonly TaskService _tasks;
    private readonly IDialogService _dialogs;
    private readonly DispatcherTimer _timer;

    public SessionViewModel(WorkSessionService sessions, TaskService tasks, IDialogService dialogs)
    {
        _sessions = sessions;
        _tasks = tasks;
        _dialogs = dialogs;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => ElapsedText = Format(_sessions.Elapsed);
        _sessions.ActiveChanged += Refresh;
        Refresh();
    }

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

            if (_dialogs.Confirm($"Работа заняла {Format(result.Duration)}.\n\nОтметить задачу «{active.Task.Title}» выполненной?",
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
            ElapsedText = Format(_sessions.Elapsed);
            _timer.Start();
        }
        else
        {
            IsActive = false;
            _timer.Stop();
        }
    }

    internal static string Format(TimeSpan t) =>
        t < TimeSpan.Zero ? "00:00:00" : $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
}
