using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace TaskPlanner.App.ViewModels;

/// <summary>Модель главного окна: боковая навигация и текущий раздел.</summary>
public partial class MainViewModel : ObservableObject
{
    public MainViewModel(TodayViewModel today, TasksViewModel tasks, GraphViewModel graph, SettingsViewModel settings,
        EnvironmentsViewModel environments, SessionViewModel session, CalendarViewModel calendar, AnalyticsViewModel analytics)
    {
        Session = session;
        _tasks = tasks;
        // Начали или завершили работу — обновить открытый раздел (статус задачи, план).
        session.SessionChanged += () => _ = CurrentPage?.ActivateAsync();

        // Нажатие на задачу в графе открывает её в разделе «Задачи».
        graph.OpenTaskRequested += OpenTask;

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

    private readonly TasksViewModel _tasks;

    public ObservableCollection<PageViewModel> Navigation { get; }

    /// <summary>Открыть карточку задачи в разделе «Задачи» (из графа, из уведомления о сроке).</summary>
    public void OpenTask(Guid taskId)
    {
        _tasks.RequestSelection(taskId);
        if (CurrentPage == _tasks)
            _ = _tasks.ActivateAsync();
        else
            CurrentPage = _tasks;
    }

    /// <summary>Узкое окно (например, экран 1366×768): боковая панель показывает только значки (PLAN 1.22).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogoMargin))]
    private bool _isCompactNav;

    public System.Windows.Thickness LogoMargin => IsCompactNav ? new(6, 0, 0, 28) : new(10, 0, 0, 28);

    /// <summary>Открыть окно быстрого добавления — подключает приложение (SystemIntegration).</summary>
    public Action? QuickAddRequested { get; set; }

    [RelayCommand]
    private void QuickAdd() => QuickAddRequested?.Invoke();

    /// <summary>Дата в заголовке: «понедельник, 21 декабря».</summary>
    public string TodayText => DateTime.Now.ToString("dddd, d MMMM", CultureInfo.CurrentCulture);

    /// <summary>Задачи изменились вне окна (быстрое добавление) — перечитать открытый раздел.</summary>
    public void RefreshCurrentPage() => _ = CurrentPage?.ActivateAsync();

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
        OnPropertyChanged(nameof(TodayText));
        if (value != null)
            _ = value.ActivateAsync();
    }
}
