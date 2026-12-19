using System.Windows;
using System.Windows.Controls;
using TaskPlanner.App.Services;

namespace TaskPlanner.App.Views;

/// <summary>Диалог выбора установленной программы с поиском.</summary>
public partial class ProgramPickerWindow : Window
{
    private IReadOnlyList<InstalledProgram> _all = [];

    public ProgramPickerWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            Status.Text = "Поиск установленных программ…";
            _all = await Task.Run(InstalledPrograms.Load);   // реестр читается в фоне, окно не замирает
            Apply();
            Search.Focus();
        };
    }

    /// <summary>Путь к выбранному .exe или null.</summary>
    public string? SelectedPath { get; private set; }

    private void Apply()
    {
        var q = Search.Text.Trim();
        var items = q.Length == 0
            ? _all
            : _all.Where(p => p.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
                              p.Path.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        List.ItemsSource = items;
        if (items.Count > 0)
            List.SelectedIndex = 0;
        Status.Text = $"Найдено: {items.Count} из {_all.Count}";
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => Apply();

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not InstalledProgram p)
            return;
        SelectedPath = p.Path;
        DialogResult = true;
    }
}
