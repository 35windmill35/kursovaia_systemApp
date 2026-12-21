using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.ViewModels;

/// <summary>Состояние формы создания и редактирования задачи (всплывающее окно раздела «Задачи»).</summary>
public partial class TaskEditorViewModel : ObservableObject
{
    public static readonly CategoryOption NoCategory = new(null, "Без категории");
    public static readonly ParentOption NoParent = new(null, "Нет (корневая задача)");

    public ObservableCollection<CategoryOption> Categories { get; } = [NoCategory];
    public ObservableCollection<ParentOption> Parents { get; } = [NoParent];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNew), nameof(Header), nameof(SaveButtonText), nameof(ArchiveButtonText))]
    private Guid? _editingId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArchiveButtonText))]
    private TaskItemStatus _status;

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private DateTime? _dueDate;
    [ObservableProperty] private string _dueTime = "23:59";
    [ObservableProperty] private Option<TaskPriority>? _priority = Options.Priorities[1];
    [ObservableProperty] private string _estimateText = string.Empty;
    [ObservableProperty] private Option<string?>? _recurrence = Options.Recurrences[0];
    [ObservableProperty] private CategoryOption? _category = NoCategory;
    [ObservableProperty] private string _newCategoryName = string.Empty;
    [ObservableProperty] private ParentOption? _parent = NoParent;
    [ObservableProperty] private string? _error;

    // ComboBox сбрасывает SelectedItem в null при очистке списка — подменяем на значение по умолчанию.
    public Guid? SelectedCategoryId => Category?.Id;

    public static readonly CategoryOption NoEnvironment = new(null, "Без окружения");

    /// <summary>Шаблоны окружений (переиспользуем CategoryOption: Id + название).</summary>
    public ObservableCollection<CategoryOption> Environments { get; } = [NoEnvironment];

    [ObservableProperty] private CategoryOption? _environment = NoEnvironment;

    /// <summary>Если окружение задачи ещё не загружено в список — не терять его при сохранении.</summary>
    private Guid? _environmentId;

    public void SetEnvironments(IEnumerable<TaskEnvironment> environments)
    {
        var selected = Environment?.Id ?? _environmentId;
        Environments.Clear();
        Environments.Add(NoEnvironment);
        foreach (var e in environments)
            Environments.Add(new CategoryOption(e.Id, e.Name));
        Environment = Environments.FirstOrDefault(e => e.Id == selected) ?? NoEnvironment;
    }

    public bool IsNew => EditingId == null;
    public string Header => IsNew ? "Новая задача" : "Редактирование задачи";
    public string SaveButtonText => IsNew ? "Создать задачу" : "Сохранить";

    /// <summary>Быстрый выбор срока: число дней от сегодня или «none» — без срока.</summary>
    [RelayCommand]
    private void SetDue(string? days)
    {
        if (!int.TryParse(days, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d))
        {
            DueDate = null;
            return;
        }
        DueDate = DateTime.Today.AddDays(d);
        if (string.IsNullOrWhiteSpace(DueTime))
            DueTime = "23:59";
    }

    /// <summary>Быстрый выбор оценки в минутах.</summary>
    [RelayCommand]
    private void SetEstimate(string? minutes) => EstimateText = minutes ?? string.Empty;
    public string ArchiveButtonText => Status == TaskItemStatus.Archived ? "Вернуть из архива" : "В архив";

    public void SetLookups(IEnumerable<Category> categories, IEnumerable<TaskItem> possibleParents)
    {
        var selectedCategory = Category?.Id;
        Categories.Clear();
        Categories.Add(NoCategory);
        foreach (var c in categories)
            Categories.Add(new CategoryOption(c.Id, c.Name));
        Category = Categories.FirstOrDefault(c => c.Id == selectedCategory) ?? NoCategory;

        _possibleParents = possibleParents.ToList();
        RebuildParents(Parent?.Id);
    }

    private List<TaskItem> _possibleParents = [];

    /// <summary>Список родителей без самой редактируемой задачи.</summary>
    private void RebuildParents(Guid? selectedParent)
    {
        Parents.Clear();
        Parents.Add(NoParent);
        foreach (var t in _possibleParents.Where(t => t.Id != EditingId))
            Parents.Add(new ParentOption(t.Id, t.Title));
        Parent = Parents.FirstOrDefault(p => p.Id == selectedParent) ?? NoParent;
    }

    public void Clear()
    {
        EditingId = null;
        Status = TaskItemStatus.New;
        Title = string.Empty;
        Description = string.Empty;
        DueDate = null;
        DueTime = "23:59";
        Priority = Options.Priorities[1];
        EstimateText = string.Empty;
        Recurrence = Options.Recurrences[0];
        Category = NoCategory;
        NewCategoryName = string.Empty;
        RebuildParents(null);
        _environmentId = null;
        Environment = NoEnvironment;
        Error = null;
    }

    public void Load(TaskItem task)
    {
        EditingId = task.Id;
        Status = task.Status;
        Title = task.Title;
        Description = task.Description ?? string.Empty;
        var due = task.DueAt?.ToLocalTime();
        DueDate = due?.Date;
        DueTime = due?.ToString("HH:mm") ?? "23:59";
        Priority = Options.Priorities.First(p => p.Value == task.Priority);
        EstimateText = task.EstimateMin?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        Recurrence = Options.Recurrence(task.RecurrenceRule);
        Category = Categories.FirstOrDefault(c => c.Id == task.CategoryId) ?? NoCategory;
        NewCategoryName = string.Empty;
        RebuildParents(task.ParentId);
        _environmentId = task.EnvironmentId;
        Environment = Environments.FirstOrDefault(e => e.Id == task.EnvironmentId) ?? NoEnvironment;
        Error = null;
    }

    /// <summary>Собирает черновик из полей формы. Категорию по названию создаёт вызывающий код.</summary>
    public bool TryBuildDraft(Guid? categoryId, out TaskDraft draft)
    {
        draft = new TaskDraft();

        DateTimeOffset? dueAt = null;
        if (DueDate is { } date)
        {
            var timeText = string.IsNullOrWhiteSpace(DueTime) ? "23:59" : DueTime.Trim();
            if (!TimeOnly.TryParseExact(timeText, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                Error = "Время срока укажите в формате ЧЧ:ММ, например 18:30.";
                return false;
            }
            var local = DateOnly.FromDateTime(date).ToDateTime(time, DateTimeKind.Local);
            dueAt = new DateTimeOffset(local);
        }

        int? estimate = null;
        if (!string.IsNullOrWhiteSpace(EstimateText))
        {
            if (!int.TryParse(EstimateText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
            {
                Error = "Оценку укажите целым числом минут.";
                return false;
            }
            estimate = minutes;
        }

        draft = new TaskDraft
        {
            Title = Title,
            Description = Description,
            DueAt = dueAt,
            Priority = Priority?.Value ?? TaskPriority.Normal,
            EstimateMin = estimate,
            RecurrenceRule = Recurrence?.Value,
            CategoryId = categoryId,
            EnvironmentId = Environment is { Id: { } envId } ? envId
                : Environments.Any(e => e.Id == _environmentId) ? null : _environmentId,
            ParentId = Parent?.Id
        };
        Error = null;
        return true;
    }
}
