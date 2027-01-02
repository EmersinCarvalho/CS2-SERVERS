using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed class RetakeHistoryDialog : Window
{
    private static readonly Brush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = Freeze(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackBorder = Freeze(0x26, 0x33, 0x44);
    private static readonly Brush FallbackText = Freeze(0xF1, 0xF5, 0xF9);
    private static readonly Brush FallbackSecondary = Freeze(0x94, 0xA3, 0xB8);
    private static readonly Brush FallbackSuccess = Freeze(0x34, 0xD3, 0x99);
    private static readonly Brush FallbackWarning = Freeze(0xFB, 0xBF, 0x24);
    private static readonly Brush FallbackError = Freeze(0xF8, 0x71, 0x71);

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    public RetakeHistoryDialog(
        Window? owner,
        string titleScope,
        IReadOnlyList<RetakeTransitionHistoryEntryDto> entries)
    {
        if (owner is not null) Owner = owner;
        Title = $"Histórico · Retake automático — {titleScope}";

        var workArea = SystemParameters.WorkArea;
        Width = Math.Max(680, Math.Min(920, workArea.Width - 64));
        Height = Math.Max(460, Math.Min(640, workArea.Height - 64));
        MinWidth = 560;
        MinHeight = 360;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12.5;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(new TextBlock
        {
            Text = $"Retake automático — {titleScope}",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("TextPrimary", FallbackText)
        });
        header.Children.Add(new TextBlock
        {
            Text = $"{entries.Count} evento(s) registado(s). Sem credenciais ou dados pessoais.",
            FontSize = 11.5,
            Foreground = Res("TextSecondary", FallbackSecondary),
            Margin = new Thickness(0, 2, 0, 0)
        });

        var list = new ListBox
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1)
        };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        AutomationProperties.SetAutomationId(list, "RetakeHistoryDialogList");

        foreach (var e in entries.OrderByDescending(x => x.TimestampUtc))
        {
            var statusColor = !e.Succeeded
                ? FallbackError
                : (e.Outcome.Contains("Aviso", StringComparison.OrdinalIgnoreCase) || e.Outcome.Contains("Cancel", StringComparison.OrdinalIgnoreCase)
                    ? FallbackWarning
                    : FallbackSuccess);

            var row = new Border
            {
                BorderBrush = Res("BorderSubtle", FallbackBorder),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(12, 8, 12, 8)
            };

            var dock = new DockPanel { LastChildFill = true };
            var right = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12, 0, 0, 0) };
            DockPanel.SetDock(right, Dock.Right);
            right.Children.Add(new TextBlock
            {
                Text = e.TimestampUtc.LocalDateTime.ToString("dd/MM/yyyy HH:mm:ss"),
                FontSize = 11,
                FontFamily = new FontFamily("Consolas"),
                Foreground = Res("TextSecondary", FallbackSecondary),
                HorizontalAlignment = HorizontalAlignment.Right
            });
            string durText = e.DurationSeconds.HasValue ? $"{e.Outcome} · {e.DurationSeconds.Value:0.0}s" : e.Outcome;
            right.Children.Add(new TextBlock
            {
                Text = durText,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = statusColor,
                HorizontalAlignment = HorizontalAlignment.Right
            });
            dock.Children.Add(right);

            var body = new StackPanel();
            string roomPart = e.RoomId.HasValue ? $" · Sala #{e.RoomId.Value}" : "";
            string idPart = e.IntegrationId > 0 ? $" (ID {e.IntegrationId})" : "";
            body.Children.Add(new TextBlock
            {
                Text = $"{e.EventKind} — {e.InstanceName}{idPart}{roomPart}",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Res("TextPrimary", FallbackText)
            });
            body.Children.Add(new TextBlock
            {
                Text = $"{e.PreviousProfile} → {e.NextProfile} · {e.Reason}",
                FontSize = 11.5,
                Foreground = Res("TextSecondary", FallbackSecondary),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });
            dock.Children.Add(body);
            row.Child = dock;
            list.Items.Add(new ListBoxItem { Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0) });
        }

        var closeBtn = new Button { Content = "Fechar", IsCancel = true, Padding = new Thickness(16, 7, 16, 7), HorizontalAlignment = HorizontalAlignment.Right };
        var footer = new Border { Margin = new Thickness(0, 10, 0, 0), Child = closeBtn };
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(header, Dock.Top);

        var root = new DockPanel { Margin = new Thickness(16) };
        root.Children.Add(header);
        root.Children.Add(footer);
        root.Children.Add(list);
        Content = root;
    }
}
