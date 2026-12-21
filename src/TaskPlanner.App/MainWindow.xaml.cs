using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using TaskPlanner.App.ViewModels;

namespace TaskPlanner.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    /// <summary>Кнопка «Фокус» открывает меню выбора длительности под собой.</summary>
    private void OnFocusButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.DataContext = button.DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
