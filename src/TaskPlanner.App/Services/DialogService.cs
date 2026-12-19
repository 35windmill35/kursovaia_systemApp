using System.Windows;

namespace TaskPlanner.App.Services;

/// <summary>Диалоги, вызываемые из моделей представления (подменяется в тестах).</summary>
public interface IDialogService
{
    bool Confirm(string message, string title = "Подтверждение");
    void ShowError(string message);
}

public sealed class DialogService : IDialogService
{
    public bool Confirm(string message, string title = "Подтверждение") =>
        MessageBox.Show(Application.Current.MainWindow!, message, title,
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    public void ShowError(string message) =>
        MessageBox.Show(Application.Current.MainWindow!, message, "Ошибка",
            MessageBoxButton.OK, MessageBoxImage.Error);
}
