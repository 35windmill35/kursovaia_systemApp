using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using TaskPlanner.App.ViewModels;

namespace TaskPlanner.App.Views;

public partial class TasksView : UserControl
{
    private TasksViewModel? _vm;

    public TasksView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm = DataContext as TasksViewModel;
        if (_vm != null)
            _vm.PropertyChanged += OnViewModelPropertyChanged;
    }

    /// <summary>При открытии формы ставим курсор в название, при закрытии окна возвращаем фокус списку (для Esc и Ctrl+N).</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TasksViewModel.DialogMode) || _vm == null)
            return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_vm.IsEditing)
            {
                TitleBox.Focus();
                TitleBox.CaretIndex = TitleBox.Text.Length;
            }
            else
            {
                Focus();
            }
        });
    }

    /// <summary>Щелчок по затемнению закрывает карточку; форму не закрывает, чтобы не потерять введённое.</summary>
    private void OnOverlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is { IsDetails: true })
            _vm.CloseDialogCommand.Execute(null);
    }
}
