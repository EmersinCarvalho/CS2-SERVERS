using System.Windows;
using System.Windows.Media;
using CS2Servers.Desktop.Controls;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;

namespace CS2Servers.Desktop;

/// <summary>
/// Standalone modal wrapper around <see cref="ExtensionDetailPanel"/> used on narrow
/// viewports (&lt; 820 px central width) so every detail and action remains accessible.
/// </summary>
public sealed class ExtensionDetailsDialog : Window
{
    public ExtensionDetailPanel DetailPanel { get; }

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackText = Freeze(0xF1, 0xF5, 0xF9);

    public ExtensionDetailsDialog(Window? owner, ExtensionComponentItem item, bool focusDependencies = false)
    {
        if (owner is not null) Owner = owner;
        Title = focusDependencies
            ? $"Dependências · {item.Name}"
            : $"Detalhes · {item.Name}";
        Width = 480;
        Height = 640;
        MinWidth = 380;
        MinHeight = 420;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = TryFindResource("BgPrimary") as Brush ?? FallbackBg;
        Foreground = TryFindResource("TextPrimary") as Brush ?? FallbackText;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        DetailPanel = new ExtensionDetailPanel
        {
            ShowCloseButton = false,
            Margin = new Thickness(12)
        };
        DetailPanel.Bind(item);
        Content = DetailPanel;
    }
}
