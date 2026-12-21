using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using TaskPlanner.App.ViewModels;

namespace TaskPlanner.App;

public partial class MainWindow : Window
{
    /// <summary>Уже этой ширины боковая панель сворачивается до значков.</summary>
    private const double CompactWidth = 1400;

    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        FitToScreen();
        SizeChanged += (_, _) => UpdateCompact();
    }

    /// <summary>
    /// Окно не больше рабочей области экрана (PLAN 1.22): на 1366×768 оно открывается развёрнутым,
    /// а минимальный размер не выходит за пределы экрана.
    /// </summary>
    private void FitToScreen()
    {
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        if (Width > area.Width || Height > area.Height)
        {
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
            WindowState = WindowState.Maximized;
        }
    }

    private void UpdateCompact()
    {
        var compact = ActualWidth < CompactWidth;
        if (_viewModel.IsCompactNav == compact)
            return;
        _viewModel.IsCompactNav = compact;
        SidebarColumn.Width = new GridLength(compact ? 92 : 232);
        Sidebar.Padding = compact ? new Thickness(10, 22, 10, 14) : new Thickness(14, 22, 14, 14);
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
