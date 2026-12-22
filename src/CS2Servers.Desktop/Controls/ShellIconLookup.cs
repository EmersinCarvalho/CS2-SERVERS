using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace CS2Servers.Desktop.Controls;

public sealed class ShellIconLookup : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        Application.Current?.TryFindResource($"Glyph{value}") ?? DependencyProperty.UnsetValue;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

