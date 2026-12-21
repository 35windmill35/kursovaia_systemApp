using System.Windows.Controls;
using System.Windows.Input;
using TaskPlanner.App.Services.Shell;
using TaskPlanner.App.ViewModels;

namespace TaskPlanner.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private SettingsViewModel? ViewModel => DataContext as SettingsViewModel;

    /// <summary>Поле «сочетание клавиш»: записывает нажатое сочетание вместо ввода текста.</summary>
    private void OnHotkeyPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (key == Key.Tab && modifiers == ModifierKeys.None)
            return; // Tab — обычный переход к следующему полю

        e.Handled = true;
        if (ViewModel == null || Hotkey.IsModifierKey(key))
            return; // ждём основную клавишу
        if (!Hotkey.IsAcceptable(modifiers, key))
        {
            ViewModel.HotkeyFailed = true;
            ViewModel.HotkeyStatus = "Нужно сочетание с Ctrl, Alt или Win, например Ctrl+Alt+N.";
            return;
        }
        ViewModel.HotkeyText = new Hotkey(modifiers, key).ToString();
    }

    private void OnHotkeyGotFocus(object sender, KeyboardFocusChangedEventArgs e) => ViewModel?.BeginHotkeyCapture();

    private void OnHotkeyLostFocus(object sender, KeyboardFocusChangedEventArgs e) => ViewModel?.EndHotkeyCapture();
}
