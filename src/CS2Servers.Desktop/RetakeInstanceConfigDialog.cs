using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core.Retake;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed class RetakeInstanceConfigDialog : Window
{
    private static readonly Brush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = Freeze(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackInput = Freeze(0x0E, 0x16, 0x22);
    private static readonly Brush FallbackBorder = Freeze(0x26, 0x33, 0x44);
    private static readonly Brush FallbackText = Freeze(0xF1, 0xF5, 0xF9);
    private static readonly Brush FallbackSecondary = Freeze(0x94, 0xA3, 0xB8);
    private static readonly Brush FallbackAccent = Freeze(0x5E, 0xEA, 0xD4);
    private static readonly Brush FallbackWarning = Freeze(0xFB, 0xBF, 0x24);
    private static readonly Brush FallbackError = Freeze(0xF8, 0x71, 0x71);

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private readonly string instanceId;
    private readonly string instanceName;
    private readonly int integrationId;
    private readonly Func<AutomaticRetakeInstanceConfigDto, RetakeValidationResultDto>? validateCallback;

    private readonly CheckBox enabledSwitch;
    private readonly ComboBox freeEngineBox;
    private readonly ComboBox reservedModeBox;
    private readonly TextBox bricsPluginBox;
    private readonly TextBox externalRetakePluginBox;
    private readonly ComboBox retakeMapBox;
    private readonly TextBox retakeHostnameBox;
    private readonly TextBox retakeMaxPlayersBox;
    private readonly PasswordBox retakePasswordBox;
    private readonly TextBox retakeCustomOptionsBox;
    private readonly CheckBox warnPlayersSwitch;
    private readonly CheckBox autoReturnSwitch;

    private readonly TextBox pollNoRoomBox;
    private readonly TextBox pollRoomBox;
    private readonly TextBox pollAlmostFullBox;
    private readonly TextBox pollFullBox;
    private readonly TextBox restartWarnSecBox;
    private readonly TextBox postCloseWaitBox;
    private readonly TextBox maxRecoveryBox;
    private readonly TextBox startupTimeoutBox;
    private readonly TextBox releaseConfirmationsBox;

    private readonly TextBlock summaryText;
    private readonly TextBlock validationText;

    public AutomaticRetakeInstanceConfigDto? ResultConfig { get; private set; }

    public RetakeInstanceConfigDialog(
        Window? owner,
        string instanceId,
        string instanceName,
        int integrationId,
        AutomaticRetakeInstanceConfigDto initialConfig,
        IReadOnlyList<string>? availableMaps = null,
        Func<AutomaticRetakeInstanceConfigDto, RetakeValidationResultDto>? validateCallback = null)
    {
        this.instanceId = instanceId;
        this.instanceName = instanceName;
        this.integrationId = integrationId;
        this.validateCallback = validateCallback;

        var norm = AutomaticRetakeSettingsNormalizer.Normalize(initialConfig with { InstanceId = instanceId });

        if (owner is not null) Owner = owner;
        Title = $"Retake automático · {instanceName}" + (integrationId > 0 ? $" (ID {integrationId})" : "");

        var workArea = SystemParameters.WorkArea;
        Width = Math.Max(600, Math.Min(720, workArea.Width - 48));
        Height = Math.Max(540, Math.Min(720, workArea.Height - 48));
        MinWidth = 520;
        MinHeight = 460;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        enabledSwitch = CreateSwitch("Ativar Retake automático", norm.Enabled, "RetakeCfgEnabledSwitch");
        freeEngineBox = new ComboBox { Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 2, 0, 7) };
        freeEngineBox.Items.Add(new ComboBoxItem { Content = "Retake nativo do CS2 (+game_alias retakes)", Tag = RetakeModeEngineKind.NativeCs2Retakes });
        freeEngineBox.Items.Add(new ComboBoxItem { Content = "Plugin Retake externo (Competitive + plugin)", Tag = RetakeModeEngineKind.ExternalPlugin });
        freeEngineBox.SelectedIndex = norm.FreeModeEngine == RetakeModeEngineKind.ExternalPlugin ? 1 : 0;
        AutomationProperties.SetAutomationId(freeEngineBox, "RetakeCfgFreeEngineBox");

        reservedModeBox = new ComboBox { Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 2, 0, 7) };
        reservedModeBox.Items.Add(new ComboBoxItem { Content = "Modo original da instância (recomendado)", Tag = "" });
        reservedModeBox.Items.Add(new ComboBoxItem { Content = "Casual (+game_type 0 +game_mode 0)", Tag = "casual" });
        reservedModeBox.Items.Add(new ComboBoxItem { Content = "Competitivo (+game_type 0 +game_mode 1)", Tag = "competitive" });
        reservedModeBox.SelectedIndex = norm.ReservedGameMode switch
        {
            "casual" => 1,
            "competitive" => 2,
            _ => 0
        };
        AutomationProperties.SetAutomationId(reservedModeBox, "RetakeCfgReservedModeBox");

        bricsPluginBox = CreateTextBox(norm.BricsPluginName, "RetakeCfgBricsBox");
        externalRetakePluginBox = CreateTextBox(norm.ExternalRetakePluginName, "RetakeCfgExtRetakeBox");
        externalRetakePluginBox.IsEnabled = freeEngineBox.SelectedIndex == 1;

        retakeMapBox = new ComboBox
        {
            IsEditable = true,
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 2, 0, 7)
        };
        var mapItems = (availableMaps is { Count: > 0 }
                ? availableMaps
                : new[] { "de_mirage", "de_inferno", "de_dust2", "de_nuke", "de_ancient", "de_anubis", "de_overpass", "de_vertigo" })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (string m in mapItems)
            retakeMapBox.Items.Add(m);
        retakeMapBox.Text = norm.RetakeInitialMap;
        AutomationProperties.SetAutomationId(retakeMapBox, "RetakeCfgMapBox");

        retakeHostnameBox = CreateTextBox(norm.RetakeHostname, "RetakeCfgHostnameBox");
        retakeMaxPlayersBox = CreateTextBox(norm.RetakeMaxPlayers.ToString(), "RetakeCfgMaxPlayersBox");
        retakePasswordBox = new PasswordBox
        {
            Background = Res("BgInput", FallbackInput),
            Foreground = Res("TextPrimary", FallbackText),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            CaretBrush = Brushes.White,
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 2, 0, 7)
        };
        retakeCustomOptionsBox = CreateTextBox(norm.RetakeCustomOptions, "RetakeCfgCustomOptionsBox");
        retakeCustomOptionsBox.AcceptsReturn = true;
        retakeCustomOptionsBox.MinHeight = 52;
        retakeCustomOptionsBox.TextWrapping = TextWrapping.Wrap;

        warnPlayersSwitch = CreateSwitch("Avisar jogadores no chat antes de reiniciar", norm.WarnPlayersBeforeRestart, "RetakeCfgWarnSwitch");
        autoReturnSwitch = CreateSwitch("Regresso automático ao Retake após encerramento", norm.AutoReturnToRetake, "RetakeCfgAutoReturnSwitch");

        pollNoRoomBox = CreateTextBox(norm.PollIntervalNoRoomSeconds.ToString(), "RetakeCfgPollNoRoomBox");
        pollRoomBox = CreateTextBox(norm.PollIntervalRoomActiveSeconds.ToString(), "RetakeCfgPollRoomBox");
        pollAlmostFullBox = CreateTextBox(norm.PollIntervalRoomAlmostFullSeconds.ToString(), "RetakeCfgPollAlmostFullBox");
        pollFullBox = CreateTextBox(norm.PollIntervalRoomFullSeconds.ToString(), "RetakeCfgPollFullBox");
        restartWarnSecBox = CreateTextBox(norm.RestartWarningSeconds.ToString(), "RetakeCfgWarnSecBox");
        postCloseWaitBox = CreateTextBox(norm.PostCloseWaitSeconds.ToString(), "RetakeCfgPostCloseBox");
        maxRecoveryBox = CreateTextBox(norm.MaxRecoveryAttempts.ToString(), "RetakeCfgMaxRecoveryBox");
        startupTimeoutBox = CreateTextBox(norm.StartupTimeoutSeconds.ToString(), "RetakeCfgStartupTimeoutBox");
        releaseConfirmationsBox = CreateTextBox(norm.RequiredReleaseConfirmations.ToString(), "RetakeCfgReleaseConfBox");

        var mainStack = new StackPanel();
        mainStack.Children.Add(enabledSwitch);
        mainStack.Children.Add(new TextBlock
        {
            Text = "O servidor permanece em Retake até que os dois capitães sejam escolhidos numa sala do Dotrak.",
            Foreground = Res("TextSecondary", FallbackSecondary),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(48, 2, 0, 10)
        });

        var twoCol1 = CreateTwoColGrid(
            Field("Modo quando livre", freeEngineBox),
            Field("Modo quando reservado (MIX)", reservedModeBox));
        mainStack.Children.Add(twoCol1);

        var twoCol2 = CreateTwoColGrid(
            Field("Plugin Brics associado (desativado no Retake)", bricsPluginBox),
            Field("Plugin Retake externo (opcional)", externalRetakePluginBox));
        mainStack.Children.Add(twoCol2);

        var twoCol3 = CreateTwoColGrid(
            Field("Mapa inicial de Retake (ou ID Workshop)", retakeMapBox),
            Field("Máximo de jogadores em Retake", retakeMaxPlayersBox));
        mainStack.Children.Add(twoCol3);

        mainStack.Children.Add(Field("Nome público do servidor em Retake", retakeHostnameBox));
        mainStack.Children.Add(Field("Password pública de Retake (vazio = livre; nunca guardada em texto simples)", retakePasswordBox));
        mainStack.Children.Add(warnPlayersSwitch);
        mainStack.Children.Add(autoReturnSwitch);

        var advGrid = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        advGrid.Children.Add(CreateTwoColGrid(
            Field("Intervalo sem sala (seg)", pollNoRoomBox),
            Field("Intervalo com sala existente (seg)", pollRoomBox)));
        advGrid.Children.Add(CreateTwoColGrid(
            Field("Intervalo sala quase cheia (seg)", pollAlmostFullBox),
            Field("Intervalo sala cheia (seg)", pollFullBox)));
        advGrid.Children.Add(CreateTwoColGrid(
            Field("Aviso antes do reinício (seg)", restartWarnSecBox),
            Field("Espera após encerramento (seg)", postCloseWaitBox)));
        advGrid.Children.Add(CreateTwoColGrid(
            Field("Máx. tentativas de recuperação", maxRecoveryBox),
            Field("Timeout de arranque (seg)", startupTimeoutBox)));
        advGrid.Children.Add(Field("Confirmações de libertação exigidas", releaseConfirmationsBox));
        advGrid.Children.Add(Field("Comandos CFG adicionais exclusivos de Retake", retakeCustomOptionsBox));

        var advancedExpander = new Expander
        {
            Header = "Configurações avançadas",
            Foreground = Res("AccentPrimary", FallbackAccent),
            FontWeight = FontWeights.SemiBold,
            IsExpanded = false,
            Margin = new Thickness(0, 4, 0, 0),
            Content = advGrid
        };
        AutomationProperties.SetAutomationId(advancedExpander, "RetakeCfgAdvancedExpander");

        summaryText = new TextBlock
        {
            Foreground = Res("TextPrimary", FallbackText),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        validationText = new TextBlock
        {
            Foreground = Res("StatusWarning", FallbackWarning),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed
        };

        var summaryPanel = new StackPanel();
        summaryPanel.Children.Add(summaryText);
        summaryPanel.Children.Add(validationText);

        var body = new StackPanel();
        body.Children.Add(Card("Configurações principais", mainStack));
        body.Children.Add(Card("Temporizações e arranque", advancedExpander));
        body.Children.Add(Card("Resumo e compatibilidade", summaryPanel));

        var cancelBtn = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(14, 7, 14, 7) };
        var validateBtn = new Button { Content = "Validar", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0) };
        var saveBtn = new Button { Content = "Aplicar configuração", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0) };
        if (TryFindResource("PrimaryButton") is Style primaryStyle)
            saveBtn.Style = primaryStyle;
        AutomationProperties.SetAutomationId(saveBtn, "RetakeCfgSaveBtn");

        validateBtn.Click += (_, _) => RefreshSummaryAndValidation();
        saveBtn.Click += (_, _) => TrySubmit();

        freeEngineBox.SelectionChanged += (_, _) =>
        {
            externalRetakePluginBox.IsEnabled = freeEngineBox.SelectedIndex == 1;
            RefreshSummaryAndValidation();
        };
        enabledSwitch.Click += (_, _) => RefreshSummaryAndValidation();
        retakeMapBox.LostFocus += (_, _) => RefreshSummaryAndValidation();
        retakeHostnameBox.TextChanged += (_, _) => RefreshSummaryAndValidation();

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        footer.Children.Add(cancelBtn);
        footer.Children.Add(validateBtn);
        footer.Children.Add(saveBtn);

        var root = new DockPanel { Margin = new Thickness(18) };
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        RefreshSummaryAndValidation();
    }

    private CheckBox CreateSwitch(string label, bool isChecked, string automationId)
    {
        var cb = new CheckBox
        {
            Content = label,
            IsChecked = isChecked,
            Margin = new Thickness(0, 4, 0, 4)
        };
        if (TryFindResource("ToggleSwitchStyle") is Style sw)
            cb.Style = sw;
        AutomationProperties.SetAutomationId(cb, automationId);
        return cb;
    }

    private TextBox CreateTextBox(string text, string automationId)
    {
        var box = new TextBox
        {
            Text = text,
            Background = Res("BgInput", FallbackInput),
            Foreground = Res("TextPrimary", FallbackText),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            CaretBrush = Brushes.White,
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 2, 0, 7)
        };
        AutomationProperties.SetAutomationId(box, automationId);
        return box;
    }

    private UIElement Field(string label, UIElement input)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 2) };
        sp.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = Res("TextSecondary", FallbackSecondary),
            Margin = new Thickness(0, 1, 0, 1)
        });
        sp.Children.Add(input);
        return sp;
    }

    private static Grid CreateTwoColGrid(UIElement left, UIElement right)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 2);
        g.Children.Add(left);
        g.Children.Add(right);
        return g;
    }

    private Border Card(string title, UIElement content)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Foreground = Res("AccentPrimary", FallbackAccent),
            Margin = new Thickness(0, 0, 0, 8)
        });
        sp.Children.Add(content);
        return new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = sp
        };
    }

    private AutomaticRetakeInstanceConfigDto BuildCurrentConfig()
    {
        int ParseInt(TextBox box, int fallback) =>
            int.TryParse(box.Text.Trim(), out int v) ? v : fallback;

        var engine = (freeEngineBox.SelectedItem as ComboBoxItem)?.Tag is RetakeModeEngineKind e
            ? e
            : RetakeModeEngineKind.NativeCs2Retakes;
        string reservedMode = (reservedModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;

        return AutomaticRetakeSettingsNormalizer.Normalize(new AutomaticRetakeInstanceConfigDto(
            InstanceId: instanceId,
            Enabled: enabledSwitch.IsChecked == true,
            FreeModeEngine: engine,
            FreeGameMode: engine == RetakeModeEngineKind.NativeCs2Retakes ? "retakes" : "competitive",
            ReservedGameMode: reservedMode,
            BricsPluginName: bricsPluginBox.Text.Trim(),
            ExternalRetakePluginName: externalRetakePluginBox.Text.Trim(),
            RetakeInitialMap: retakeMapBox.Text.Trim(),
            RetakeHostname: retakeHostnameBox.Text.Trim(),
            RetakeMaxPlayers: ParseInt(retakeMaxPlayersBox, 10),
            RetakePassword: retakePasswordBox.Password,
            RetakeCustomOptions: retakeCustomOptionsBox.Text,
            WarnPlayersBeforeRestart: warnPlayersSwitch.IsChecked == true,
            AutoReturnToRetake: autoReturnSwitch.IsChecked == true,
            PollIntervalNoRoomSeconds: ParseInt(pollNoRoomBox, 15),
            PollIntervalRoomActiveSeconds: ParseInt(pollRoomBox, 10),
            PollIntervalRoomAlmostFullSeconds: ParseInt(pollAlmostFullBox, 5),
            PollIntervalRoomFullSeconds: ParseInt(pollFullBox, 3),
            RestartWarningSeconds: ParseInt(restartWarnSecBox, 10),
            PostCloseWaitSeconds: ParseInt(postCloseWaitBox, 30),
            MaxRecoveryAttempts: ParseInt(maxRecoveryBox, 3),
            StartupTimeoutSeconds: ParseInt(startupTimeoutBox, 90),
            RequiredReleaseConfirmations: ParseInt(releaseConfirmationsBox, 2)));
    }

    private void RefreshSummaryAndValidation()
    {
        var cfg = BuildCurrentConfig();
        string modeText = cfg.FreeModeEngine == RetakeModeEngineKind.NativeCs2Retakes ? "Retake nativo CS2" : $"Retake externo ({cfg.ExternalRetakePluginName})";
        string resText = string.IsNullOrWhiteSpace(cfg.ReservedGameMode) ? "modo original da instância" : cfg.ReservedGameMode;
        string stateText = cfg.Enabled ? "Ativado" : "Desativado";

        summaryText.Text =
            $"Estado: {stateText} · Instância: {instanceName}" + (integrationId > 0 ? $" · ID Dotrak: {integrationId}" : "") + "\n" +
            $"Perfil livre: {modeText} · Mapa: {cfg.RetakeInitialMap} · Slots: {cfg.RetakeMaxPlayers} · Plugin '{cfg.BricsPluginName}' desativado\n" +
            $"Perfil reservado: {resText} · Plugin '{cfg.BricsPluginName}' ativado · Gatilho: 2 capitães confirmados\n" +
            $"Verificação: {cfg.PollIntervalNoRoomSeconds}s / {cfg.PollIntervalRoomActiveSeconds}s / {cfg.PollIntervalRoomAlmostFullSeconds}s / {cfg.PollIntervalRoomFullSeconds}s · Aviso: {cfg.RestartWarningSeconds}s · Espera pós-fecho: {cfg.PostCloseWaitSeconds}s";

        if (validateCallback is null)
        {
            validationText.Visibility = Visibility.Collapsed;
            return;
        }

        var result = validateCallback(cfg);
        if (result.Errors.Count > 0)
        {
            validationText.Foreground = Res("StatusError", FallbackError);
            validationText.Text = string.Join("\n", result.Errors.Select(e => $"• {e}"));
            validationText.Visibility = Visibility.Visible;
        }
        else if (result.Warnings.Count > 0)
        {
            validationText.Foreground = Res("StatusWarning", FallbackWarning);
            validationText.Text = string.Join("\n", result.Warnings.Select(w => $"• {w}"));
            validationText.Visibility = Visibility.Visible;
        }
        else
        {
            validationText.Foreground = Res("AccentPrimary", FallbackAccent);
            validationText.Text = result.Summary;
            validationText.Visibility = Visibility.Visible;
        }
    }

    internal AutomaticRetakeInstanceConfigDto BuildConfigForTest() => BuildCurrentConfig();

    private void TrySubmit()
    {
        var cfg = BuildCurrentConfig();
        if (validateCallback is not null && cfg.Enabled)
        {
            var result = validateCallback(cfg);
            if (!result.IsValid)
            {
                validationText.Foreground = Res("StatusError", FallbackError);
                validationText.Text = string.Join("\n", result.Errors.Select(e => $"• {e}"));
                validationText.Visibility = Visibility.Visible;
                return;
            }
        }

        ResultConfig = cfg;
        DialogResult = true;
    }
}
