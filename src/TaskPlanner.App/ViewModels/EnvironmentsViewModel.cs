using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.ViewModels;

/// <summary>Раздел «Окружения» (ФТ-7): именованные шаблоны с ресурсами и порядком запуска.</summary>
public partial class EnvironmentsViewModel : PageViewModel
{
    private readonly EnvironmentService _service;
    private readonly IDialogService _dialogs;

    public EnvironmentsViewModel(EnvironmentService service, IDialogService dialogs)
    {
        _service = service;
        _dialogs = dialogs;
        Resources = new ResourceListViewModel(dialogs);
    }

    public override string Title => "Окружения";
    public override string Icon => "\uE7F4";

    public ObservableCollection<TaskEnvironment> Environments { get; } = [];
    public ResourceListViewModel Resources { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    private TaskEnvironment? _selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Header))]
    private Guid? _editingId;

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _status;

    public string Header => EditingId == null ? "Новое окружение" : "Окружение";

    public override Task ActivateAsync() => ReloadAsync(Selected?.Id);

    partial void OnSelectedChanged(TaskEnvironment? value)
    {
        if (value == null)
            return;
        EditingId = value.Id;
        Name = value.Name;
        Resources.Load(value.Resources);
        Error = null;
        Status = null;
    }

    [RelayCommand]
    private void New()
    {
        Selected = null;
        EditingId = null;
        Name = string.Empty;
        Resources.Clear();
        Error = null;
        Status = null;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        try
        {
            var saved = await _service.SaveAsync(EditingId, Name, Resources.ToDrafts());
            await ReloadAsync(saved.Id);
            Status = "Сохранено.";
        }
        catch (ValidationException ex)
        {
            Error = ex.Message;
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось сохранить окружение: " + ex.GetBaseException().Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        if (Selected is not { } env)
            return;
        if (!_dialogs.Confirm($"Удалить окружение «{env.Name}»? Задачи, которые его используют, останутся без окружения " +
                              "(их собственные ресурсы сохранятся)."))
            return;
        try
        {
            await _service.DeleteAsync(env.Id);
            New();
            await ReloadAsync(null);
        }
        catch (Exception ex)
        {
            _dialogs.ShowError(ex.GetBaseException().Message);
        }
    }

    private bool CanDelete() => Selected != null;

    private async Task ReloadAsync(Guid? select)
    {
        try
        {
            var list = await _service.ListAsync();
            Environments.Clear();
            foreach (var e in list)
                Environments.Add(e);
            var toSelect = Environments.FirstOrDefault(e => e.Id == select);
            if (toSelect != null)
                Selected = toSelect;
            else if (EditingId != null)
                New();
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Не удалось загрузить окружения: " + ex.GetBaseException().Message);
        }
    }
}
