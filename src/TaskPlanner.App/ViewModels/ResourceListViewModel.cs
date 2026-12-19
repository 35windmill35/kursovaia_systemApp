using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Environments;

namespace TaskPlanner.App.ViewModels;

/// <summary>Строка списка ресурсов в форме.</summary>
public partial class ResourceRow : ObservableObject
{
    public ResourceRow(ResourceType type, string target, string? args)
    {
        _type = ResourceListViewModel.Types.First(t => t.Value == type);
        _target = target;
        _args = args ?? string.Empty;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanBrowse), nameof(TargetHint), nameof(IsApplication))]
    private Option<ResourceType> _type;

    [ObservableProperty] private string _target;
    [ObservableProperty] private string _args;

    public bool CanBrowse => Type.Value is ResourceType.Application or ResourceType.File or ResourceType.Folder;

    public bool IsApplication => Type.Value == ResourceType.Application;

    public string TargetHint => Type.Value switch
    {
        ResourceType.Application => "Путь к программе (.exe)",
        ResourceType.File => "Путь к файлу",
        ResourceType.Folder => "Путь к папке",
        ResourceType.Url => "https://…",
        _ => "Команда, например: code ."
    };

    public ResourceDraft ToDraft() => new(Type.Value, Target, Args);
}

/// <summary>
/// Редактируемый список ресурсов: добавление, удаление, порядок запуска (вверх/вниз), выбор файла.
/// Используется и в шаблоне окружения, и в собственных ресурсах задачи.
/// </summary>
public partial class ResourceListViewModel(IDialogService dialogs) : ObservableObject
{
    public static IReadOnlyList<Option<ResourceType>> Types { get; } =
        Enum.GetValues<ResourceType>().Select(t => new Option<ResourceType>(t, EnvironmentService.TypeTitle(t))).ToList();

    public ObservableCollection<ResourceRow> Items { get; } = [];

    public bool IsEmpty => Items.Count == 0;

    public void Load(IEnumerable<Resource> resources)
    {
        Items.Clear();
        foreach (var r in resources.OrderBy(r => r.LaunchOrder))
            Items.Add(new ResourceRow(r.Type, r.Target, r.Args));
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void Clear() => Load([]);

    public IReadOnlyList<ResourceDraft> ToDrafts() => Items.Select(i => i.ToDraft()).ToList();

    [RelayCommand]
    private void Add(string? type)
    {
        var t = Enum.TryParse<ResourceType>(type, out var parsed) ? parsed : ResourceType.Application;
        var row = new ResourceRow(t, string.Empty, null);
        Items.Add(row);
        OnPropertyChanged(nameof(IsEmpty));
        if (row.CanBrowse)
            Browse(row);
    }

    [RelayCommand]
    private void Remove(ResourceRow? row)
    {
        if (row != null && Items.Remove(row))
            OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void MoveUp(ResourceRow? row) => Move(row, -1);

    [RelayCommand]
    private void MoveDown(ResourceRow? row) => Move(row, +1);

    [RelayCommand]
    private void Browse(ResourceRow? row)
    {
        if (row == null)
            return;
        var path = row.Type.Value switch
        {
            ResourceType.Application => dialogs.PickFile("Выберите программу", "Программы (*.exe)|*.exe|Все файлы|*.*"),
            ResourceType.File => dialogs.PickFile("Выберите файл"),
            ResourceType.Folder => dialogs.PickFolder("Выберите папку"),
            _ => null
        };
        if (path != null)
            row.Target = path;
    }

    /// <summary>Выбрать программу из списка установленных (PLAN 2.20).</summary>
    [RelayCommand]
    private void PickProgram(ResourceRow? row)
    {
        if (row == null)
            return;
        if (dialogs.PickInstalledProgram() is { } path)
            row.Target = path;
    }

    private void Move(ResourceRow? row, int delta)
    {
        if (row == null)
            return;
        var i = Items.IndexOf(row);
        var j = i + delta;
        if (i < 0 || j < 0 || j >= Items.Count)
            return;
        Items.Move(i, j);
    }
}
