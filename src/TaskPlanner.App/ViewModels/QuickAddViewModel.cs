using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.ViewModels;

/// <summary>
/// Окно быстрого добавления по глобальному сочетанию клавиш (ФТ-3, PLAN 1.16).
/// Строка разбирается на лету: срок, приоритет, категория и оценка видны под полем ещё до сохранения.
/// </summary>
public partial class QuickAddViewModel(TaskService tasks, IClock clock) : ObservableObject
{
    public const string EmptyTitleHint = "Введите название задачи — например: «Купить продукты завтра»";

    [ObservableProperty] private string _text = string.Empty;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isSaved;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool _isBusy;

    [ObservableProperty] private string? _dueText;
    [ObservableProperty] private string? _priorityText;
    [ObservableProperty] private string? _categoryText;
    [ObservableProperty] private string? _estimateText;
    [ObservableProperty] private bool _hasPreview;

    /// <summary>Задача сохранена — окно показывает «Добавлено» и закрывается.</summary>
    public event Action<TaskItem>? Saved;

    partial void OnTextChanged(string value)
    {
        Error = null;
        var r = QuickAddParser.Parse(value, clock.Now.LocalDateTime);
        DueText = r.DueLocal is { } d ? FormatDue(d, clock.Now.LocalDateTime) : null;
        PriorityText = r.Priority is { } p ? Options.Title(p) : null;
        CategoryText = r.CategoryName;
        EstimateText = r.EstimateMin is { } m ? FormatMinutes(m) : null;
        HasPreview = DueText != null || PriorityText != null || CategoryText != null || EstimateText != null;
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        var r = QuickAddParser.Parse(Text, clock.Now.LocalDateTime);
        if (!r.IsValid)
        {
            Error = EmptyTitleHint;
            return;
        }

        IsBusy = true;
        try
        {
            Guid? categoryId = r.CategoryName is { } name
                ? (await tasks.GetOrCreateCategoryAsync(name)).Id
                : null;
            var task = await tasks.CreateAsync(r.ToDraft(categoryId, TimeZoneInfo.Local));
            IsSaved = true;
            Saved?.Invoke(task);
        }
        catch (ValidationException ex)
        {
            Error = ex.Message;
        }
        catch (Exception ex)
        {
            Error = "Не удалось сохранить: " + ex.GetBaseException().Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanSave() => !IsBusy;

    private static string FormatDue(DateTime due, DateTime now)
    {
        var days = (due.Date - now.Date).Days;
        var time = due.ToString("HH:mm");
        return days switch
        {
            0 => $"сегодня, {time}",
            1 => $"завтра, {time}",
            2 => $"послезавтра, {time}",
            < 7 => due.ToString("dddd, dd.MM, HH:mm"),
            _ => due.ToString("dd MMMM yyyy, HH:mm")
        };
    }

    private static string FormatMinutes(int minutes) => minutes switch
    {
        < 60 => $"{minutes} мин",
        _ when minutes % 60 == 0 => $"{minutes / 60} ч",
        _ => $"{minutes / 60} ч {minutes % 60} мин"
    };
}
