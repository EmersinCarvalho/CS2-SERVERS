using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public enum FirstRunAction
{
    Continue,
    ConfigureNewBase,
    SelectExistingBase,
    CreateInstance,
    ExploreDemo
}

public sealed class FirstRunWindow : Window
{
    private static readonly Brush FallbackBg = FrozenBrush(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = FrozenBrush(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackBorder = FrozenBrush(0x26, 0x33, 0x44);
    private static readonly Brush FallbackText = FrozenBrush(0xF1, 0xF5, 0xF9);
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

    public FirstRunAction SelectedAction { get; private set; } = FirstRunAction.Continue;

    public FirstRunWindow()
    {
        Title = $"Bem-vindo ao {AppMetadata.ProductName}";
        Width = 620;
        Height = 520;
        MinWidth = 480;
        MinHeight = 400;
        MaxHeight = 600;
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
        var continueBtn = new Button
        {
            Content = "Continuar para o painel",
            Padding = new Thickness(14, 6, 14, 6),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        AutomationProperties.SetAutomationId(continueBtn, "FirstRunContinueBtn");
        continueBtn.Click += (_, _) => { SelectedAction = FirstRunAction.Continue; DialogResult = true; };
        footer.Children.Add(continueBtn);
        root.Children.Add(footer);

        var body = new StackPanel();
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var welcomeTitle = new TextBlock
        {
            Text = $"Bem-vindo ao {AppMetadata.ProductName} ({AppMetadata.Version})",
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("TextPrimary", FallbackText)
        };
        AutomationProperties.SetAutomationId(welcomeTitle, "FirstRunWelcomeTitle");
        body.Children.Add(welcomeTitle);

        body.Children.Add(new TextBlock
        {
            Text = "Ainda não existem instâncias ou uma base CS2 verificada neste perfil. Escolha como pretende começar:",
            Foreground = Res("AccentPrimary", FallbackAccent),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 12)
        });

        var infoBox = new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 14)
        };
        infoBox.Child = new TextBlock
        {
            Text = "• Nenhuma transferência do SteamCMD ou do CS2 é iniciada automaticamente sem a sua confirmação.\n" +
                   "• Espaço recomendado em disco para a base CS2 (AppID 730): pelo menos 80 GiB livres na instalação inicial e 10 GiB para atualizações.\n" +
                   $"• Perfis e credenciais ficam guardados em {AppMetadata.GetProfileDirectory()} (independente da V1 em C:\\CS2Manager).",
            Foreground = Res("TextPrimary", FallbackText),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(infoBox);

        var actions = new StackPanel();
        actions.Children.Add(BuildActionButton(
            "Configurar nova base CS2 e instalar SteamCMD",
            "FirstRunConfigureBaseBtn",
            FirstRunAction.ConfigureNewBase,
            isPrimary: true));
        actions.Children.Add(BuildActionButton(
            "Selecionar uma instalação V2 existente",
            "FirstRunSelectBaseBtn",
            FirstRunAction.SelectExistingBase));
        actions.Children.Add(BuildActionButton(
            "Criar a primeira instância de servidor",
            "FirstRunCreateInstanceBtn",
            FirstRunAction.CreateInstance));
        actions.Children.Add(BuildActionButton(
            "Explorar em modo de demonstração (sem alterar o perfil)",
            "FirstRunDemoBtn",
            FirstRunAction.ExploreDemo));

        body.Children.Add(actions);

        var noteBox = new Border
        {
            Background = Res("StatusWarningSubtle", FallbackWarnSubtle),
            BorderBrush = Res("StatusWarning", FallbackWarn),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 8, 0, 0)
        };
        noteBox.Child = new TextBlock
        {
            Text = "Nota: pode voltar a aceder a todas estas opções a qualquer momento no menu lateral e em Configurações.",
            Foreground = Res("StatusWarning", FallbackWarn),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(noteBox);
    }

    private Button BuildActionButton(string text, string autoId, FirstRunAction action, bool isPrimary = false)
    {
        var btn = new Button
        {
            Content = text,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(14, 9, 14, 9),
            Margin = new Thickness(0, 0, 0, 8)
        };
        if (isPrimary && TryFindResource("PrimaryButton") is Style primaryStyle)
            btn.Style = primaryStyle;
        AutomationProperties.SetAutomationId(btn, autoId);
        btn.Click += (_, _) => { SelectedAction = action; DialogResult = true; };
        return btn;
    }
}
