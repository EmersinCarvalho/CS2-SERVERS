using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Extensions;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed class ExtensionAutoUpdateSettingsDialog : Window
{
    private readonly ComboBox intervalCombo = new() { Margin = new Thickness(0, 4, 0, 12), Padding = new Thickness(8, 6, 8, 6) };
    private readonly CheckBox onlyWhenStoppedCheck = new()
    {
        Content = "Atualizar apenas com servidores parados ou vazios confirmados",
        Margin = new Thickness(0, 0, 0, 10)
    };
    private readonly TextBlock summaryText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };

    public int SelectedIntervalMinutes { get; private set; }
    public bool OnlyUpdateWhenEmptyOrStopped { get; private set; }
    public bool OpenConfigEditorRequested { get; private set; }

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = Freeze(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackBorder = Freeze(0x26, 0x33, 0x44);
    private static readonly Brush FallbackAccent = Freeze(0x5E, 0xEA, 0xD4);
    private static readonly Brush FallbackText = Freeze(0xF1, 0xF5, 0xF9);
    private static readonly Brush FallbackSecondary = Freeze(0x94, 0xA3, 0xB8);

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    public ExtensionAutoUpdateSettingsDialog(
        Window? owner,
        PluginAutoUpdateSettings currentSettings,
        bool serviceAvailable,
        Action? onOpenConfigEditor = null)
    {
        if (owner is not null) Owner = owner;
        Title = "Configurações de atualização automática";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        MinWidth = 420;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        AutomationProperties.SetAutomationId(intervalCombo, "ExtSettingsIntervalCombo");
        AutomationProperties.SetAutomationId(onlyWhenStoppedCheck, "ExtSettingsOnlyStoppedCheck");

        onlyWhenStoppedCheck.Foreground = Res("TextPrimary", FallbackText);
        summaryText.Foreground = Res("TextSecondary", FallbackSecondary);

        (int Minutes, string Label)[] options =
        [
            (15, "A cada 15 minutos"),
            (30, "A cada 30 minutos"),
            (60, "A cada 1 hora"),
            (180, "A cada 3 horas"),
            (360, "A cada 6 horas"),
            (720, "A cada 12 horas"),
            (1440, "A cada 24 horas")
        ];

        int selectedIndex = 2;
        for (int i = 0; i < options.Length; i++)
        {
            intervalCombo.Items.Add(new ComboBoxItem { Tag = options[i].Minutes, Content = options[i].Label });
            if (options[i].Minutes == currentSettings.CheckIntervalMinutes)
                selectedIndex = i;
        }
        intervalCombo.SelectedIndex = selectedIndex;
        intervalCombo.IsEnabled = serviceAvailable;
        onlyWhenStoppedCheck.IsChecked = currentSettings.OnlyUpdateWhenEmptyOrStopped;
        onlyWhenStoppedCheck.IsEnabled = serviceAvailable;

        string last = currentSettings.LastCheckUtc?.LocalDateTime.ToString("g") ?? "Nunca";
        string next = currentSettings.NextCheckUtc?.LocalDateTime.ToString("g") ?? "—";
        summaryText.Text = serviceAvailable
            ? $"Última verificação: {last}\nPróxima verificação prevista: {next}" +
              (string.IsNullOrWhiteSpace(currentSettings.LastCheckSummary) ? "" : $"\nResumo: {currentSettings.LastCheckSummary}")
            : "Serviço automático de atualização indisponível neste contexto (apenas modo manual).";

        var card = new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 14, 16, 14),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "Periodicidade de verificação (GitHub)", FontWeight = FontWeights.SemiBold, Foreground = Res("AccentPrimary", FallbackAccent) },
                    intervalCombo,
                    onlyWhenStoppedCheck,
                    summaryText
                }
            }
        };

        var sharedNote = new TextBlock
        {
            Text = "Nota: alterações de frameworks, extensões e plugins afetam todas as instâncias da mesma base CS2 partilhada e exigem paragem controlada.",
            FontSize = 11.5,
            Foreground = Res("TextTertiary", FallbackSecondary),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0)
        };

        var openEditorBtn = new Button
        {
            Content = "Editor de configurações (CFG/JSON)…",
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 0),
            IsEnabled = onOpenConfigEditor is not null
        };
        openEditorBtn.Click += (_, _) =>
        {
            OpenConfigEditorRequested = true;
            onOpenConfigEditor?.Invoke();
        };

        var cancelBtn = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        var saveBtn = new Button { Content = "Guardar", IsDefault = true, IsEnabled = serviceAvailable, Padding = new Thickness(14, 6, 14, 6) };
        if (TryFindResource("PrimaryButton") is Style primaryStyle)
            saveBtn.Style = primaryStyle;
        AutomationProperties.SetAutomationId(saveBtn, "ExtSettingsSaveBtn");

        saveBtn.Click += (_, _) =>
        {
            SelectedIntervalMinutes = (intervalCombo.SelectedItem as ComboBoxItem)?.Tag is int mins
                ? mins
                : currentSettings.CheckIntervalMinutes;
            OnlyUpdateWhenEmptyOrStopped = onlyWhenStoppedCheck.IsChecked == true;
            DialogResult = true;
        };

        var footer = new DockPanel { Margin = new Thickness(0, 16, 0, 0), LastChildFill = false };
        DockPanel.SetDock(openEditorBtn, Dock.Left);
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(rightBtns, Dock.Right);
        rightBtns.Children.Add(cancelBtn);
        rightBtns.Children.Add(saveBtn);
        footer.Children.Add(openEditorBtn);
        footer.Children.Add(rightBtns);

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Children = { card, sharedNote, footer }
        };
    }
}
