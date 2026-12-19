using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.ViewModels;

/// <summary>
/// Раздел «Сегодня» (черновой вариант): просроченные задачи и задачи со сроком сегодня.
/// План дня по интервалам с метками «Занято»/«Закреплено» появится вместе с планировщиком (PLAN 2.12).
/// </summary>
public partial class TodayViewModel(TaskService service, DependencyService dependencies, IDialogService dialogs, IClock clock) : PageViewModel
{
    public override string Title => "Сегодня";

    public ObservableCollection<TaskRow> Tasks { get; } = [];

    [ObservableProperty] private string _header = string.Empty;
    [ObservableProperty] private string _emptyText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(CompleteCommand))]
    private TaskRow? _selectedTask;

    public bool HasSelection => SelectedTask != null;

    public override async Task ActivateAsync()
    {
        var now = clock.Now;
        Header = $"План на {now:d MMMM}";
        var selectedId = SelectedTask?.Id;
        try
        {
            var tasks = await service.GetForDayAsync(DateOnly.FromDateTime(now.Date));
            var blockers = await dependencies.GetBlockersAsync();
            Tasks.Clear();
            foreach (var t in tasks)
                Tasks.Add(new TaskRow(t, null, now, blockers.GetValueOrDefault(t.Id)));
            EmptyText = Tasks.Count == 0 ? "На сегодня задач нет." : string.Empty;
            SelectedTask = Tasks.FirstOrDefault(r => r.Id == selectedId) ?? Tasks.FirstOrDefault();
        }
        catch (Exception ex)
        {
            dialogs.ShowError("Не удалось загрузить задачи на сегодня: " + ex.GetBaseException().Message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task CompleteAsync()
    {
        if (SelectedTask is not { } row)
            return;
        try
        {
            await service.CompleteAsync(row.Id);
            SelectedTask = null;
            await ActivateAsync();
        }
        catch (Exception ex)
        {
            dialogs.ShowError(ex.GetBaseException().Message);
        }
    }
}
