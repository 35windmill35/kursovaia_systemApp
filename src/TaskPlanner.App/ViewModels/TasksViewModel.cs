using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.ViewModels;

/// <summary>Режим всплывающего окна раздела «Задачи».</summary>
public enum TaskDialogMode
{
    None,
    /// <summary>Карточка задачи: все сведения, связи и действия.</summary>
    Details,
    /// <summary>Форма создания или редактирования.</summary>
    Edit
}

/// <summary>
/// Раздел «Задачи»: компактный список с поиском и фильтрами. По щелчку на задаче открывается карточка
/// во всплывающем окне внутри приложения; там же — форма создания и редактирования.
/// </summary>
public partial class TasksViewModel : PageViewModel
{
    public static readonly CategoryOption AllCategories = new(null, "Все категории");

    private readonly TaskService _service;
    private readonly DependencyService _dependencies;
    private readonly EnvironmentService _environments;
    private readonly IDialogService _dialogs;
    private readonly IClock _clock;
    private CancellationTokenSource? _searchDebounce;
    private bool _suppressReload;

    public TasksViewModel(TaskService service, DependencyService dependencies, EnvironmentService environments,
        IDialogService dialogs, IClock clock)
    {
        _service = service;
        _dependencies = dependencies;
        _environments = environments;
        TaskResources = new ResourceListViewModel(dialogs);
        _dialogs = dialogs;
        _clock = clock;
        _selectedCategoryFilter = AllCategories;
        _selectedStatusFilter = Options.StatusFilters[0];
    }

    public override string Title => "Задачи";
    public override string Icon => "\uE9D5";

    public ObservableCollection<TaskRow> Tasks { get; } = [];
    public ObservableCollection<CategoryOption> CategoryFilters { get; } = [AllCategories];
    public IReadOnlyList<Option<TaskItemStatus?>> StatusFilters => Options.StatusFilters;
    public TaskEditorViewModel Editor { get; } = new();

    /// <summary>Собственные ресурсы задачи — открываются вместе с ресурсами окружения (ФТ-7).</summary>
    public ResourceListViewModel TaskResources { get; }

    // --- Зависимости редактируемой задачи (ФТ-5) ---
    public ObservableCollection<DependencyItem> Predecessors { get; } = [];
    public ObservableCollection<DependencyItem> Successors { get; } = [];
    public ObservableCollection<TaskOption> DependencyCandidates { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddPredecessorCommand))]
    private TaskOption? _selectedDependencyCandidate;

    [ObservableProperty] private string? _dependencyError;

    public bool HasSuccessors => Successors.Count > 0;

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private CategoryOption? _selectedCategoryFilter;
    [ObservableProperty] private Option<TaskItemStatus?>? _selectedStatusFilter;
    [ObservableProperty] private bool _showArchived;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _summary = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(ToggleArchiveCommand), nameof(DeleteCommand))]
    private TaskRow? _selectedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDialogOpen), nameof(IsDetails), nameof(IsEditing))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private TaskDialogMode _dialogMode;

    public bool IsDialogOpen => DialogMode != TaskDialogMode.None;
    public bool IsDetails => DialogMode == TaskDialogMode.Details;
    public bool IsEditing => DialogMode == TaskDialogMode.Edit;

    /// <summary>Список пуст — показать подсказку вместо пустого места.</summary>
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string _emptyText = string.Empty;

    /// <summary>Задача, которую нужно выбрать при следующем входе в раздел (переход из графа).</summary>
    private Guid? _pendingSelection;

    public void RequestSelection(Guid taskId) => _pendingSelection = taskId;

    public override async Task ActivateAsync()
    {
        var select = _pendingSelection;
        _pendingSelection = null;
        if (select != null)
            DialogMode = TaskDialogMode.Details; // переход из графа: сразу открыть карточку задачи
        await ReloadAsync(select);
    }

    partial void OnSearchTextChanged(string value) => DebouncedReload();
    partial void OnSelectedCategoryFilterChanged(CategoryOption? value) => FireAndForgetReload();
    partial void OnSelectedStatusFilterChanged(Option<TaskItemStatus?>? value) => FireAndForgetReload();
    partial void OnShowArchivedChanged(bool value) => FireAndForgetReload();

    partial void OnSelectedTaskChanged(TaskRow? value)
    {
        if (value != null)
            Editor.Load(value.Task);
        _ = LoadDependenciesAsync(value?.Id);
        _ = LoadTaskResourcesAsync(value?.Id);
    }

    // --- Всплывающее окно ---

    [RelayCommand]
    private void OpenTask(TaskRow? row)
    {
        if (row == null)
            return;
        if (SelectedTask == row)
            OnSelectedTaskChanged(row); // та же строка: перечитать форму, связи и ресурсы
        else
            SelectedTask = row;
        DialogMode = TaskDialogMode.Details;
    }

    [RelayCommand]
    private void NewTask()
    {
        SelectedTask = null;
        Editor.Clear();
        TaskResources.Clear();
        _ = LoadDependenciesAsync(null);
        DialogMode = TaskDialogMode.Edit;
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Edit()
    {
        Editor.Error = null;
        DialogMode = TaskDialogMode.Edit;
    }

    /// <summary>Отмена правки: вернуть исходные значения и показать карточку (или закрыть окно новой задачи).</summary>
    [RelayCommand]
    private void CancelEdit()
    {
        if (SelectedTask is { } row)
        {
            OnSelectedTaskChanged(row);
            DialogMode = TaskDialogMode.Details;
        }
        else
        {
            CloseDialog();
        }
    }

    [RelayCommand]
    private void CloseDialog()
    {
        DialogMode = TaskDialogMode.None;
        SelectedTask = null;
    }

    /// <summary>Esc: из формы — отмена правки, из карточки — закрыть окно.</summary>
    [RelayCommand]
    private void Escape()
    {
        if (IsEditing)
            CancelEdit();
        else if (IsDetails)
            CloseDialog();
    }

    [RelayCommand(CanExecute = nameof(CanAddPredecessor))]
    private async Task AddPredecessorAsync()
    {
        if (Editor.EditingId is not { } taskId || SelectedDependencyCandidate is not { } candidate)
            return;
        try
        {
            await _dependencies.AddAsync(candidate.Id, taskId);
            await ReloadAsync(selectId: taskId);   // обновит и колонку «Ждёт», и списки связей
        }
        catch (ValidationException ex)
        {
            DependencyError = ex.Message;
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось добавить связь: " + ex.GetBaseException().Message);
        }
    }

    [RelayCommand]
    private async Task RemovePredecessorAsync(DependencyItem? item)
    {
        if (Editor.EditingId is not { } taskId || item == null)
            return;
        await RunAsync(async () =>
        {
            await _dependencies.RemoveAsync(item.Id, taskId);
            await ReloadAsync(selectId: taskId);
        });
    }

    private async Task LoadTaskResourcesAsync(Guid? taskId)
    {
        if (taskId is not { } id)
        {
            TaskResources.Clear();
            return;
        }
        try
        {
            var resources = await _environments.GetTaskResourcesAsync(id);
            if (SelectedTask?.Id == id)
                TaskResources.Load(resources);
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось загрузить ресурсы задачи: " + ex.GetBaseException().Message);
        }
    }

    private bool CanAddPredecessor() => Editor.EditingId != null && SelectedDependencyCandidate != null;

    /// <summary>Загружает связи выбранной задачи и список задач, от которых её можно сделать зависимой.</summary>
    private async Task LoadDependenciesAsync(Guid? taskId)
    {
        DependencyError = null;
        if (taskId is not { } id)
        {
            Predecessors.Clear();
            Successors.Clear();
            DependencyCandidates.Clear();
            OnPropertyChanged(nameof(HasSuccessors));
            AddPredecessorCommand.NotifyCanExecuteChanged();
            return;
        }

        try
        {
            var deps = await _dependencies.GetForTaskAsync(id);
            var graph = await _dependencies.GetGraphAsync();
            var open = await _service.SearchAsync(TaskFilter.All);
            if (SelectedTask?.Id != id)
                return; // пока грузили, пользователь выбрал другую задачу

            Predecessors.Clear();
            foreach (var t in deps.Predecessors)
                Predecessors.Add(new DependencyItem(t.Id, t.Title, t.IsClosed));
            Successors.Clear();
            foreach (var t in deps.Successors)
                Successors.Add(new DependencyItem(t.Id, t.Title, t.IsClosed));

            // В кандидаты не попадают уже связанные задачи и те, что дали бы цикл.
            var linked = deps.Predecessors.Select(t => t.Id).ToHashSet();
            DependencyCandidates.Clear();
            foreach (var t in open.Where(t => !t.IsClosed && t.Id != id && !linked.Contains(t.Id)
                                              && !graph.WouldCreateCycle(t.Id, id))
                                  .OrderBy(t => t.Title))
                DependencyCandidates.Add(new TaskOption(t.Id, t.Title));
            SelectedDependencyCandidate = null;
            OnPropertyChanged(nameof(HasSuccessors));
            AddPredecessorCommand.NotifyCanExecuteChanged();
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось загрузить связи задачи: " + ex.GetBaseException().Message);
        }
    }

    [RelayCommand(CanExecute = nameof(IsEditing))]
    private async Task SaveAsync()
    {
        try
        {
            Guid? categoryId = Editor.SelectedCategoryId;
            if (!string.IsNullOrWhiteSpace(Editor.NewCategoryName))
                categoryId = (await _service.GetOrCreateCategoryAsync(Editor.NewCategoryName)).Id;

            if (!Editor.TryBuildDraft(categoryId, out var draft))
                return;

            var drafts = TaskResources.ToDrafts();
            EnvironmentService.Validate(drafts); // до сохранения задачи, чтобы не сохранить её наполовину
            var saved = Editor.EditingId is { } id
                ? await _service.UpdateAsync(id, draft)
                : await _service.CreateAsync(draft);
            await _environments.SetTaskResourcesAsync(saved.Id, drafts);

            DialogMode = TaskDialogMode.Details; // после сохранения — карточка, где можно добавить связи
            await ReloadAsync(selectId: saved.Id);
        }
        catch (ValidationException ex)
        {
            Editor.Error = ex.Message;
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось сохранить задачу: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>Отметка «выполнено» в строке списка или в карточке; повторный щелчок возвращает задачу в работу.</summary>
    [RelayCommand]
    private async Task ToggleDoneAsync(TaskRow? row)
    {
        if (row == null)
            return;
        await RunAsync(async () =>
        {
            var select = SelectedTask?.Id;
            if (row.IsArchived)
                await _service.RestoreAsync(row.Id);
            else if (row.IsDone)
                await _service.SetStatusAsync(row.Id, TaskItemStatus.New);
            else
            {
                var next = await _service.CompleteAsync(row.Id);
                if (select == row.Id && next != null)
                    select = next.Id; // у повторяющейся задачи в карточке показываем следующее повторение
            }
            await ReloadAsync(selectId: select);
        });
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task ToggleArchiveAsync()
    {
        if (SelectedTask is not { } row)
            return;
        await RunAsync(async () =>
        {
            if (row.Task.Status == TaskItemStatus.Archived)
                await _service.RestoreAsync(row.Id);
            else
                await _service.ArchiveAsync(row.Id);
            await ReloadAsync(selectId: row.Id);
        });
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteAsync()
    {
        if (SelectedTask is not { } row)
            return;
        if (!_dialogs.Confirm($"Удалить задачу «{row.Title}» вместе с подзадачами? Это действие нельзя отменить."))
            return;
        await RunAsync(async () =>
        {
            await _service.DeleteAsync(row.Id);
            CloseDialog();
            Editor.Clear();
            await ReloadAsync();
        });
    }

    [RelayCommand]
    private Task RefreshAsync() => ReloadAsync(SelectedTask?.Id);

    private bool HasSelection() => SelectedTask != null;

    private async Task ReloadAsync(Guid? selectId = null)
    {
        if (_suppressReload)
            return;

        selectId ??= SelectedTask?.Id;
        IsBusy = true;
        try
        {
            var filter = new TaskFilter
            {
                Text = SearchText,
                CategoryId = SelectedCategoryFilter?.Id,
                Status = SelectedStatusFilter?.Value,
                IncludeArchived = ShowArchived
            };

            var tasksTask = _service.SearchAsync(filter);
            var categories = await _service.GetCategoriesAsync();
            var tasks = await tasksTask;
            var blockers = await _dependencies.GetBlockersAsync();
            // Для выбора родителя и подписи «Родитель» нужны все незакрытые задачи, а не только отфильтрованные.
            var openTasks = await _service.SearchAsync(new TaskFilter());

            UpdateCategoryFilters(categories);
            Editor.SetEnvironments(await _environments.ListAsync());
            Editor.SetLookups(categories, openTasks.Where(t => !t.IsClosed).OrderBy(t => t.Title));

            var titles = openTasks.Concat(tasks).DistinctBy(t => t.Id).ToDictionary(t => t.Id, t => t.Title);
            var now = _clock.Now;
            TaskRow MakeRow(TaskItem t) => new(t, t.ParentId is { } p ? titles.GetValueOrDefault(p) : null, now,
                blockers.GetValueOrDefault(t.Id));

            Tasks.Clear();
            foreach (var t in tasks)
                Tasks.Add(MakeRow(t));

            Summary = $"Задач: {Tasks.Count}  ·  просрочено: {Tasks.Count(r => r.IsOverdue)}  ·  " +
                      $"ждут других: {Tasks.Count(r => r.IsBlocked)}";
            IsEmpty = Tasks.Count == 0;
            var filtered = !string.IsNullOrWhiteSpace(SearchText) || SelectedCategoryFilter?.Id != null
                           || SelectedStatusFilter?.Value != null;
            EmptyText = filtered
                ? "По этим условиям задач не нашлось. Попробуйте изменить поиск или фильтры."
                : "Задач пока нет. Нажмите «Новая задача», чтобы добавить первую.";

            var toSelect = Tasks.FirstOrDefault(r => r.Id == selectId);
            if (toSelect == null && selectId is { } sid && IsDialogOpen)
            {
                // Открытая задача могла выпасть из списка из-за фильтра (например, ушла в архив) — карточку не закрываем.
                var task = await _service.GetAsync(sid);
                if (task != null)
                    toSelect = MakeRow(task);
            }
            if (toSelect == null && (IsDetails || (IsEditing && Editor.EditingId != null)))
                DialogMode = TaskDialogMode.None; // задачу удалили — закрыть окно
            SelectedTask = toSelect; // строки пересозданы, поэтому выбор и связи всегда перезагружаются
            if (toSelect == null && Editor.EditingId != null && Editor.EditingId == selectId)
                Editor.Clear();
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось загрузить задачи: " + ex.GetBaseException().Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void UpdateCategoryFilters(IReadOnlyList<Category> categories)
    {
        var selected = SelectedCategoryFilter?.Id;
        _suppressReload = true;
        try
        {
            CategoryFilters.Clear();
            CategoryFilters.Add(AllCategories);
            foreach (var c in categories)
                CategoryFilters.Add(new CategoryOption(c.Id, c.Name));
            SelectedCategoryFilter = CategoryFilters.FirstOrDefault(c => c.Id == selected) ?? AllCategories;
        }
        finally
        {
            _suppressReload = false;
        }
    }

    private async void FireAndForgetReload() => await ReloadAsync();

    /// <summary>Поиск по мере ввода с задержкой, чтобы не обращаться к БД на каждую букву.</summary>
    private async void DebouncedReload()
    {
        _searchDebounce?.Cancel();
        var cts = _searchDebounce = new CancellationTokenSource();
        try
        {
            await Task.Delay(250, cts.Token);
            await ReloadAsync();
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (ValidationException ex)
        {
            _dialogs.ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            _dialogs.ShowError(ex.GetBaseException().Message);
        }
    }
}
