using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TaskPlanner.App.ViewModels;

/// <summary>Модель главного окна: боковая навигация и текущий раздел.</summary>
public partial class MainViewModel : ObservableObject
{
    public MainViewModel(TodayViewModel today, TasksViewModel tasks, GraphViewModel graph)
    {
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
            new PlaceholderViewModel("Календарь",
                "Календарная сетка с перетаскиванием задач и импорт из Google Календаря (ФТ-6) — этап 2."),
            graph,
            new PlaceholderViewModel("Окружения",
                "Шаблоны окружений и команды «Начать работу» / «Завершить работу» (ФТ-7, ФТ-8) — этап 2."),
            new PlaceholderViewModel("Аналитика",
                "Диаграмма Ганта, тепловая карта нагрузки, оценка и факт (ФТ-9) — этап 2."),
            new PlaceholderViewModel("Настройки",
                "Рабочий график, тема оформления, автозапуск, резервное копирование.")
        ];
    }

    public ObservableCollection<PageViewModel> Navigation { get; }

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
