using System.Windows;
using TaskPlanner.App.ViewModels;

namespace TaskPlanner.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
