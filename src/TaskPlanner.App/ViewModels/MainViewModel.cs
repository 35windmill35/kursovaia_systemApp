using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TaskPlanner.App.ViewModels;

/// <summary>Модель главного окна: боковая навигация и текущий раздел.</summary>
public partial class MainViewModel : ObservableObject
{
    public MainViewModel(TodayViewModel today, TasksViewModel tasks, GraphViewModel graph, SettingsViewModel settings,
        EnvironmentsViewModel environments, SessionViewModel session, CalendarViewModel calendar, AnalyticsViewModel analytics)
    {
        Session = session;
        // Начали или завершили работу — обновить открытый раздел (статус задачи, план).
        session.SessionChanged += () => _ = CurrentPage?.ActivateAsync();

        // Нажатие на задачу в графе открывает её в разделе «Задачи».
        graph.OpenTaskRequested += id =>
        {
            tasks.RequestSelection(id);
            CurrentPage = tasks;
        };

        Navigation =
        [
            today,
            tasks,
            calendar,
            graph,
            environments,
            analytics,
            settings
        ];
    }

    public ObservableCollection<PageViewModel> Navigation { get; }

    /// <summary>Панель активной сессии работы.</summary>
    public SessionViewModel Session { get; }

    [ObservableProperty] private PageViewModel? _currentPage;

    public Task InitializeAsync()
    {
        CurrentPage = Navigation[0];
        return Task.CompletedTask;
    }

    partial void OnCurrentPageChanged(PageViewModel? value)
    {
        if (value != null)
            _ = value.ActivateAsync();
    }
}
