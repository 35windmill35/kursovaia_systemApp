using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.ViewModels;

/// <summary>Раздел «Задачи»: список с поиском и фильтрами, редактор выбранной задачи.</summary>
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
    [NotifyCanExecuteChangedFor(nameof(CompleteCommand), nameof(ToggleArchiveCommand), nameof(DeleteCommand))]
    private TaskRow? _selectedTask;

    /// <summary>Задача, которую нужно выбрать при следующем входе в раздел (переход из графа).</summary>
    private Guid? _pendingSelection;

    public void RequestSelection(Guid taskId) => _pendingSelection = taskId;

    public override Task ActivateAsync()
    {
        var select = _pendingSelection;
        _pendingSelection = null;
        return ReloadAsync(select);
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

    [RelayCommand]
    private void NewTask()
    {
        SelectedTask = null;
        Editor.Clear();
        TaskResources.Clear();
        _ = LoadDependenciesAsync(null);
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

    [RelayCommand]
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

    [RelayCommand(CanExecute = nameof(CanCompleteSelected))]
    private async Task CompleteAsync()
    {
        if (SelectedTask is not { } row)
            return;
        await RunAsync(async () =>
        {
            var next = await _service.CompleteAsync(row.Id);
            await ReloadAsync(selectId: next?.Id ?? row.Id);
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
            Editor.Clear();
            await ReloadAsync();
        });
    }

    [RelayCommand]
    private Task RefreshAsync() => ReloadAsync(SelectedTask?.Id);

    private bool HasSelection() => SelectedTask != null;
    private bool CanCompleteSelected() => SelectedTask is { IsDone: false };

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
            Tasks.Clear();
            foreach (var t in tasks)
                Tasks.Add(new TaskRow(t, t.ParentId is { } p ? titles.GetValueOrDefault(p) : null, now,
                    blockers.GetValueOrDefault(t.Id)));

            Summary = $"Найдено задач: {Tasks.Count}, просрочено: {Tasks.Count(r => r.IsOverdue)}, " +
                      $"ждут других: {Tasks.Count(r => r.IsBlocked)}";

            var toSelect = Tasks.FirstOrDefault(r => r.Id == selectId);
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
