using System.Windows;

namespace CS2Servers.Desktop.Controls;

/// <summary>
/// Propriedades anexadas leves do Design System V2.1 (placeholder sem dependências externas).
/// </summary>
public static class TextBoxAssist
{
    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.RegisterAttached(
            "Placeholder",
            typeof(string),
            typeof(TextBoxAssist),
            new PropertyMetadata(""));

    public static string GetPlaceholder(DependencyObject obj) =>
        (string)obj.GetValue(PlaceholderProperty);

    public static void SetPlaceholder(DependencyObject obj, string value) =>
        obj.SetValue(PlaceholderProperty, value);
}
