using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CS2Servers.Core.Extensions;
using CS2Servers.Desktop.Controls;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;

namespace CS2Servers.Desktop;

/// <summary>
/// Wide modal window wrapping <see cref="ExtensionDetailPanel"/> so component metadata,
/// verification state, inline plugin scope management, discovered configs, and all actions
/// remain readable across 800×600, 1366×768, and 100%/125%/150% DPI scaling.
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

    public ExtensionDetailsDialog(
        Window? owner,
        ExtensionComponentItem item,
        bool focusDependencies = false,
        IReadOnlyList<ScopeInstanceOption>? scopeOptions = null,
        IReadOnlyList<FrameworkStatus>? frameworks = null,
        IReadOnlyList<PluginConfigFileInfo>? discoveredConfigs = null)
    {
        if (owner is not null) Owner = owner;
        Title = focusDependencies
            ? $"Dependências · {item.Name}"
            : (item.IsPlugin ? $"Configurar · {item.Name}" : $"Detalhes · {item.Name}");

        var workArea = SystemParameters.WorkArea;
        Width = Math.Max(540, Math.Min(860, workArea.Width - 48));
        Height = Math.Max(440, Math.Min(680, workArea.Height - 48));
        MinWidth = Math.Min(540, workArea.Width - 24);
        MinHeight = Math.Min(420, workArea.Height - 24);
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = TryFindResource("BgPrimary") as Brush ?? FallbackBg;
        Foreground = TryFindResource("TextPrimary") as Brush ?? FallbackText;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };

        DetailPanel = new ExtensionDetailPanel
        {
            ShowCloseButton = true,
            Margin = new Thickness(12)
        };
        DetailPanel.CloseRequested += Close;
        DetailPanel.Bind(item, scopeOptions, frameworks, discoveredConfigs);
        Content = DetailPanel;
    }
}