using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using TaskPlanner.App.ViewModels;

namespace TaskPlanner.App.Views;

/// <summary>
/// Компактное окно быстрого добавления (ФТ-3): открывается поверх всех окон по глобальному сочетанию,
/// Enter — сохранить, Esc или щелчок мимо окна — закрыть.
/// </summary>
public partial class QuickAddWindow : Window
{
    private bool _closing;

    public QuickAddWindow(QuickAddViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.Saved += _ =>
        {
            // Короткое «Задача добавлена», затем окно закрывается само
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                SafeClose();
            };
            timer.Start();
        };
        Loaded += OnLoaded;
        Deactivated += (_, _) => SafeClose();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                SafeClose();
            }
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // По центру рабочей области, ближе к верху — как строка поиска
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - ActualWidth) / 2;
        Top = area.Top + area.Height * 0.22;
        Activate();
        Input.Focus();
        Keyboard.Focus(Input);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _closing = true;
        base.OnClosing(e);
    }

    private void SafeClose()
    {
        if (!_closing)
            Close();
    }
}
