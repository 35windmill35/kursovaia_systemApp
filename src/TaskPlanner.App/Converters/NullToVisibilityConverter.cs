using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace TaskPlanner.App.Converters;

/// <summary>
/// null или пустая строка → Collapsed, иначе Visible. При Invert = true — наоборот
/// (например, чтобы показывать подсказку, когда ничего не выбрано).
/// </summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasValue = value switch
        {
            null => false,
            string s => s.Length > 0,
            _ => true
        };
        return hasValue ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
