using System.Windows;
using Microsoft.Win32;

namespace TaskPlanner.App.Services;

/// <summary>Диалоги, вызываемые из моделей представления (подменяется в тестах).</summary>
public interface IDialogService
{
    bool Confirm(string message, string title = "Подтверждение");

    /// <summary>Да — true, Нет — false, Отмена — null.</summary>
    bool? AskYesNoCancel(string message, string title = "Подтверждение");

    void ShowError(string message);
    void ShowInfo(string message, string title = "Планировщик");

    /// <summary>Выбор файла; null — пользователь отказался.</summary>
    string? PickFile(string title, string filter = "Все файлы|*.*");

    /// <summary>Выбор папки; null — пользователь отказался.</summary>
    string? PickFolder(string title);

    /// <summary>Куда сохранить файл; null — пользователь отказался.</summary>
    string? PickSaveFile(string title, string filter, string defaultName);

    /// <summary>Выбор из установленных программ (путь к .exe); null — отказ.</summary>
    string? PickInstalledProgram();
}

public sealed class DialogService : IDialogService
{
    private static Window? Owner => Application.Current?.MainWindow;

    public bool Confirm(string message, string title = "Подтверждение") =>
        Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    public bool? AskYesNoCancel(string message, string title = "Подтверждение") =>
        Show(message, title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null
        };

    public void ShowError(string message) =>
        Show(message, "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);

    public void ShowInfo(string message, string title = "Планировщик") =>
        Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    public string? PickFile(string title, string filter = "Все файлы|*.*")
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog(Owner) == true ? dialog.FolderName : null;
    }

    public string? PickSaveFile(string title, string filter, string defaultName)
    {
        var dialog = new SaveFileDialog { Title = title, Filter = filter, FileName = defaultName, AddExtension = true };
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public string? PickInstalledProgram()
    {
        var window = new Views.ProgramPickerWindow { Owner = Owner };
        return window.ShowDialog() == true ? window.SelectedPath : null;
    }

    private static MessageBoxResult Show(string message, string title, MessageBoxButton buttons, MessageBoxImage icon) =>
        Owner is { IsVisible: true } owner
            ? MessageBox.Show(owner, message, title, buttons, icon)
            : MessageBox.Show(message, title, buttons, icon);
}
