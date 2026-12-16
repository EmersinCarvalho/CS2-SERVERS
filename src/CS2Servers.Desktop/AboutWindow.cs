using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed class AboutWindow : Window
{
    private static readonly Brush FallbackBg = FrozenBrush(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = FrozenBrush(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackBorder = FrozenBrush(0x26, 0x33, 0x44);
    private static readonly Brush FallbackText = FrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly Brush FallbackMuted = FrozenBrush(0x94, 0xA3, 0xB8);
    private static readonly Brush FallbackAccent = FrozenBrush(0x5E, 0xEA, 0xD4);
    private static readonly Brush FallbackWarn = FrozenBrush(0xFB, 0xBF, 0x24);
    private static readonly Brush FallbackWarnSubtle = FrozenBrush(0x1F, 0xFB, 0xBF, 0x24);

    private static SolidColorBrush FrozenBrush(byte r, byte g, byte b) => FrozenBrush(0xFF, r, g, b);

    private static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    public AboutWindow()
    {
        Title = $"Sobre — {AppMetadata.ProductName}";
        Width = 580;
        Height = 470;
        MinWidth = 460;
        MinHeight = 360;
        MaxHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        UseLayoutRounding = true;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        var root = new DockPanel { Margin = new Thickness(18) };
        Content = root;

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var closeBtn = new Button
        {
            Content = "Fechar",
            IsCancel = true,
            IsDefault = true,
            Padding = new Thickness(16, 6, 16, 6),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        if (TryFindResource("PrimaryButton") is Style primaryStyle)
            closeBtn.Style = primaryStyle;
        AutomationProperties.SetAutomationId(closeBtn, "AboutCloseBtn");
        footer.Children.Add(closeBtn);
        root.Children.Add(footer);

        var body = new StackPanel();
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var header = new TextBlock
        {
            Text = AppMetadata.ProductName,
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("TextPrimary", FallbackText)
        };
        AutomationProperties.SetAutomationId(header, "AboutProductTitle");
        body.Children.Add(header);

        var versionText = new TextBlock
        {
            Text = $"Versão {AppMetadata.Version} · {AppMetadata.Platform} · {AppMetadata.Architecture}",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("AccentPrimary", FallbackAccent),
            Margin = new Thickness(0, 4, 0, 14)
        };
        AutomationProperties.SetAutomationId(versionText, "AboutVersionText");
        body.Children.Add(versionText);

        var card = new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var cardStack = new StackPanel();
        card.Child = cardStack;

        AddRow(cardStack, "Pasta da aplicação:", AppContext.BaseDirectory, "AboutAppPathText");
        AddRow(cardStack, "Dados do utilizador:", AppMetadata.GetProfileDirectory(), "AboutDataPathText");
        AddRow(cardStack, "Base CS2 configurada:", InstallationPathStore.SelectedRoot, "AboutBasePathText");
        body.Children.Add(card);

        var infoCard = new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderSubtle", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10)
        };
        infoCard.Child = new TextBlock
        {
            Text = "• As palavras-passe e tokens RCON são protegidos localmente através de Windows DPAPI (CurrentUser).\n" +
                   "• O SteamCMD e o servidor dedicado do CS2 (AppID 730) são geridos separadamente através do módulo Base CS2 e não são incluídos no instalador.\n" +
                   "• A instalação V2 é independente da instalação V1 em C:\\CS2Manager.",
            Foreground = Res("TextPrimary", FallbackText),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(infoCard);

        var warnCard = new Border
        {
            Background = Res("StatusWarningSubtle", FallbackWarnSubtle),
            BorderBrush = Res("StatusWarning", FallbackWarn),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8)
        };
        warnCard.Child = new TextBlock
        {
            Text = "Nota de segurança: esta versão não possui assinatura de código digital (Authenticode); o Windows SmartScreen pode solicitar confirmação manual na primeira execução.",
            Foreground = Res("StatusWarning", FallbackWarn),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(warnCard);
    }

    private void AddRow(StackPanel parent, string label, string value, string autoId)
    {
        parent.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = Res("TextSecondary", FallbackMuted),
            Margin = new Thickness(0, 4, 0, 1)
        });
        var val = new TextBlock
        {
            Text = value,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Foreground = Res("TextPrimary", FallbackText),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        };
        AutomationProperties.SetAutomationId(val, autoId);
        parent.Children.Add(val);
    }
}
