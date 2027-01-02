using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core.Integrations;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

/// <summary>
/// Advanced settings modal ("Configurações da integração") for MixCS2.pt and custom integrations.
/// Never displays stored tokens — only "Credencial configurada" or "Credencial não configurada".
/// </summary>
public sealed class SiteIntegrationAdvancedDialog : Window
{
    private static readonly Brush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = Freeze(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackInput = Freeze(0x0E, 0x16, 0x22);
    private static readonly Brush FallbackBorder = Freeze(0x26, 0x33, 0x44);
    private static readonly Brush FallbackText = Freeze(0xF1, 0xF5, 0xF9);
    private static readonly Brush FallbackSecondary = Freeze(0x94, 0xA3, 0xB8);
    private static readonly Brush FallbackAccent = Freeze(0x5E, 0xEA, 0xD4);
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

    private readonly SiteIntegrationDto site;
    private readonly Func<ValidateAndUpdateCredentialRequest, CancellationToken, Task<SiteSyncActionResultDto>>? validateAndUpdateCredentialAsync;
    private readonly Func<string, CancellationToken, Task<SiteSyncActionResultDto>>? recoverSyncAsync;

    private readonly TextBox nameBox;
    private readonly TextBox urlBox;
    private readonly TextBox installIdBox;
    private readonly TextBlock credentialStatusText;
    private readonly StackPanel tokenChangePanel;
    private readonly PasswordBox candidateTokenBox;
    private readonly TextBox intervalBox;
    private readonly TextBox timeoutBox;
    private readonly TextBlock feedbackText;

    public SaveSiteIntegrationRequest? ResultSaveRequest { get; private set; }
    public bool SettingsChangedExternally { get; private set; }

    public SiteIntegrationAdvancedDialog(
        Window? owner,
        SiteIntegrationDto site,
        int defaultTimeoutSeconds,
        Func<ValidateAndUpdateCredentialRequest, CancellationToken, Task<SiteSyncActionResultDto>>? validateAndUpdateCredentialAsync = null,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>>? recoverSyncAsync = null)
    {
        this.site = site;
        this.validateAndUpdateCredentialAsync = validateAndUpdateCredentialAsync;
        this.recoverSyncAsync = recoverSyncAsync;

        if (owner is not null) Owner = owner;
        Title = $"Configurações da integração · {site.Name}";

        var workArea = SystemParameters.WorkArea;
        Width = Math.Max(560, Math.Min(680, workArea.Width - 48));
        Height = Math.Max(520, Math.Min(680, workArea.Height - 48));
        MinWidth = 480;
        MinHeight = 420;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        nameBox = CreateTextBox(site.Name, "AdvSiteNameBox");
        urlBox = CreateTextBox(site.ApiUrl, "AdvSiteUrlBox");
        installIdBox = CreateTextBox(site.InstallationId, "AdvSiteInstallIdBox");
        intervalBox = CreateTextBox(site.HeartbeatIntervalSeconds.ToString(), "AdvSiteIntervalBox");
        timeoutBox = CreateTextBox(defaultTimeoutSeconds.ToString(), "AdvSiteTimeoutBox");
        timeoutBox.IsReadOnly = true;

        credentialStatusText = new TextBlock
        {
            Text = site.HasCredential ? "Credencial configurada" : "Credencial não configurada",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = site.HasCredential ? Res("StatusSuccess", FallbackSuccess) : Res("StatusWarning", FallbackWarning),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(credentialStatusText, "AdvSiteCredStatus");

        candidateTokenBox = new PasswordBox
        {
            Background = Res("BgInput", FallbackInput),
            Foreground = Res("TextPrimary", FallbackText),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            CaretBrush = Brushes.White,
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 4, 0, 6)
        };
        AutomationProperties.SetAutomationId(candidateTokenBox, "AdvSiteCandidateTokenBox");

        var validateTokenBtn = new Button
        {
            Content = "Validar e guardar token",
            Padding = new Thickness(12, 6, 12, 6),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        if (TryFindResource("PrimaryButton") is Style ps) validateTokenBtn.Style = ps;
        validateTokenBtn.Click += async (_, _) => await ValidateAndSaveTokenAsync();

        tokenChangePanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 2) };
        tokenChangePanel.Children.Add(new TextBlock
        {
            Text = "Nova credencial Bearer (validada via /health antes de substituir a atual):",
            FontSize = 11.5,
            Foreground = Res("TextSecondary", FallbackSecondary)
        });
        tokenChangePanel.Children.Add(candidateTokenBox);
        tokenChangePanel.Children.Add(validateTokenBtn);

        var changeTokenBtn = new Button
        {
            Content = "Alterar token",
            Padding = new Thickness(10, 5, 10, 5),
            FontSize = 12
        };
        AutomationProperties.SetAutomationId(changeTokenBtn, "AdvSiteChangeTokenBtn");
        changeTokenBtn.Click += (_, _) =>
        {
            tokenChangePanel.Visibility = tokenChangePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (tokenChangePanel.Visibility == Visibility.Visible)
                candidateTokenBox.Focus();
        };

        var credRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(changeTokenBtn, Dock.Right);
        credRow.Children.Add(changeTokenBtn);
        credRow.Children.Add(credentialStatusText);

        var connectionCard = CreateCard("Ligação e credenciais");
        var connStack = (StackPanel)connectionCard.Child;
        connStack.Children.Add(CreateLabel("Nome da integração"));
        connStack.Children.Add(nameBox);
        connStack.Children.Add(CreateLabel("URL da API (HTTPS)"));
        connStack.Children.Add(urlBox);
        connStack.Children.Add(CreateLabel("Identificação da instalação (X-CS2-Installation-Id)"));
        connStack.Children.Add(installIdBox);
        connStack.Children.Add(CreateLabel("Estado das credenciais (protegidas por DPAPI)"));
        connStack.Children.Add(credRow);
        connStack.Children.Add(tokenChangePanel);

        var timingGrid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        timingGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timingGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        timingGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var intPanel = new StackPanel();
        intPanel.Children.Add(CreateLabel("Intervalo de heartbeat (15–300 seg)"));
        intPanel.Children.Add(intervalBox);
        Grid.SetColumn(intPanel, 0);
        timingGrid.Children.Add(intPanel);

        var toPanel = new StackPanel();
        toPanel.Children.Add(CreateLabel("Timeout de expiração no site (seg)"));
        toPanel.Children.Add(timeoutBox);
        Grid.SetColumn(toPanel, 2);
        timingGrid.Children.Add(toPanel);

        var diagCard = CreateCard("Diagnóstico técnico");
        var diagStack = (StackPanel)diagCard.Child;
        diagStack.Children.Add(timingGrid);

        var seqGrid = new Grid { Margin = new Thickness(0, 6, 0, 8) };
        seqGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        seqGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var seqSent = new StackPanel();
        seqSent.Children.Add(CreateLabel("Última sequência enviada"));
        seqSent.Children.Add(new TextBlock
        {
            Text = site.LastSentSequence > 0 ? $"#{site.LastSentSequence}" : "—",
            FontFamily = new FontFamily("Consolas"),
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("TextPrimary", FallbackText)
        });
        Grid.SetColumn(seqSent, 0);
        seqGrid.Children.Add(seqSent);

        var seqAcc = new StackPanel();
        seqAcc.Children.Add(CreateLabel("Última sequência aceite"));
        seqAcc.Children.Add(new TextBlock
        {
            Text = site.LastAcceptedSequence is > 0 ? $"#{site.LastAcceptedSequence.Value}" : "—",
            FontFamily = new FontFamily("Consolas"),
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("AccentPrimary", FallbackAccent)
        });
        Grid.SetColumn(seqAcc, 1);
        seqGrid.Children.Add(seqAcc);
        diagStack.Children.Add(seqGrid);

        string diagSummary = string.IsNullOrWhiteSpace(site.LastFailureDetail) && string.IsNullOrWhiteSpace(site.LastErrorCode)
            ? "Sem erros técnicos recentes."
            : $"{(string.IsNullOrWhiteSpace(site.LastErrorCode) ? "" : $"Código: {site.LastErrorCode}\n")}{site.LastFailureDetail ?? site.LastError}";
        diagStack.Children.Add(new Border
        {
            Background = Res("BgInput", FallbackInput),
            BorderBrush = Res("BorderSubtle", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7),
            Child = new TextBlock
            {
                Text = diagSummary,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.2,
                Foreground = Res("TextSecondary", FallbackSecondary),
                TextWrapping = TextWrapping.Wrap
            }
        });

        var diagActions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        var recoverBtn = new Button { Content = "Recuperar sincronização", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 4) };
        AutomationProperties.SetAutomationId(recoverBtn, "AdvSiteRecoverBtn");
        recoverBtn.Click += async (_, _) => await RunRecoverAsync();
        diagActions.Children.Add(recoverBtn);

        if (site.IsBuiltInMixCs2)
        {
            var restoreDefaultsBtn = new Button { Content = "Restaurar valores predefinidos", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 4) };
            AutomationProperties.SetAutomationId(restoreDefaultsBtn, "AdvSiteRestoreDefaultsBtn");
            restoreDefaultsBtn.Click += (_, _) =>
            {
                nameBox.Text = MixCs2Defaults.Name;
                urlBox.Text = MixCs2Defaults.ApiUrl;
                installIdBox.Text = MixCs2Defaults.InstallationId;
                intervalBox.Text = MixCs2Defaults.HeartbeatIntervalSeconds.ToString();
                ShowFeedback("Valores predefinidos do MixCS2.pt carregados. Clique em Guardar para aplicar.", false);
            };
            diagActions.Children.Add(restoreDefaultsBtn);
        }
        diagStack.Children.Add(diagActions);

        feedbackText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 6, 2, 0),
            Visibility = Visibility.Collapsed
        };

        var bodyStack = new StackPanel();
        bodyStack.Children.Add(connectionCard);
        bodyStack.Children.Add(diagCard);
        bodyStack.Children.Add(feedbackText);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = bodyStack
        };

        var cancelBtn = new Button { Content = "Cancelar", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancelBtn.Click += (_, _) => { DialogResult = false; Close(); };

        var saveBtn = new Button { Content = "Guardar", Padding = new Thickness(16, 7, 16, 7) };
        if (TryFindResource("PrimaryButton") is Style pStyle) saveBtn.Style = pStyle;
        AutomationProperties.SetAutomationId(saveBtn, "AdvSiteSaveBtn");
        saveBtn.Click += (_, _) => OnSaveClick();

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        footer.Children.Add(cancelBtn);
        footer.Children.Add(saveBtn);

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(scroll, 0);
        Grid.SetRow(footer, 1);
        root.Children.Add(scroll);
        root.Children.Add(footer);
        Content = root;
    }

    private async Task ValidateAndSaveTokenAsync()
    {
        if (validateAndUpdateCredentialAsync is null)
        {
            ShowFeedback("Validação online indisponível neste modo.", true);
            return;
        }
        string candidate = candidateTokenBox.Password;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            ShowFeedback("Introduza o novo token antes de validar.", true);
            return;
        }

        ShowFeedback("A validar credencial no servidor…", false);
        var res = await validateAndUpdateCredentialAsync(new ValidateAndUpdateCredentialRequest(
            site.Id, urlBox.Text.Trim(), installIdBox.Text.Trim(), candidate), CancellationToken.None);
        if (res.Succeeded)
        {
            candidateTokenBox.Clear();
            tokenChangePanel.Visibility = Visibility.Collapsed;
            credentialStatusText.Text = "Credencial configurada";
            credentialStatusText.Foreground = Res("StatusSuccess", FallbackSuccess);
            SettingsChangedExternally = true;
            ShowFeedback(res.Message, false);
        }
        else
        {
            ShowFeedback(res.Message, true);
        }
    }

    private async Task RunRecoverAsync()
    {
        if (recoverSyncAsync is null)
            return;
        ShowFeedback("A reconciliar sequência com o site…", false);
        var res = await recoverSyncAsync(site.Id, CancellationToken.None);
        SettingsChangedExternally = true;
        ShowFeedback(res.Message, !res.Succeeded);
    }

    private void OnSaveClick()
    {
        if (!SiteIntegrationSyncService.TryValidateApiUrl(urlBox.Text, out _, out _, out string? urlErr))
        {
            ShowFeedback(urlErr ?? "URL HTTPS inválida.", true);
            return;
        }
        if (!int.TryParse(intervalBox.Text.Trim(), out int interval) || interval < 15 || interval > 300)
        {
            ShowFeedback("O intervalo de heartbeat deve estar entre 15 e 300 segundos.", true);
            return;
        }

        bool urlChanged = !string.Equals(
            site.ApiUrl.Trim().TrimEnd('/'),
            urlBox.Text.Trim().TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);
        if (urlChanged && string.IsNullOrWhiteSpace(candidateTokenBox.Password))
        {
            tokenChangePanel.Visibility = Visibility.Visible;
            ShowFeedback("A URL da API foi alterada. Por segurança, introduza a nova credencial Bearer antes de guardar.", true);
            return;
        }

        var existingMappings = site.Mappings
            .Select(m => new SiteInstanceMappingInput(m.ManagerInstanceId, m.SiteServerId, m.Enabled))
            .ToArray();

        ResultSaveRequest = new SaveSiteIntegrationRequest(
            site.Id,
            string.IsNullOrWhiteSpace(nameBox.Text) ? MixCs2Defaults.Name : nameBox.Text.Trim(),
            urlBox.Text.Trim(),
            string.IsNullOrWhiteSpace(installIdBox.Text) ? MixCs2Defaults.InstallationId : installIdBox.Text.Trim(),
            string.IsNullOrWhiteSpace(candidateTokenBox.Password) ? null : candidateTokenBox.Password.Trim(),
            site.Enabled,
            site.IsPaused,
            site.HealthRule,
            interval,
            existingMappings);

        DialogResult = true;
        Close();
    }

    private void ShowFeedback(string msg, bool isError)
    {
        feedbackText.Text = msg;
        feedbackText.Foreground = isError ? Res("StatusError", FallbackError) : Res("StatusSuccess", FallbackSuccess);
        feedbackText.Visibility = Visibility.Visible;
    }

    private Border CreateCard(string heading)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = heading,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("AccentPrimary", FallbackAccent),
            Margin = new Thickness(0, 0, 0, 8)
        });
        return new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = stack
        };
    }

    private TextBlock CreateLabel(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        Foreground = Res("TextSecondary", FallbackSecondary),
        Margin = new Thickness(0, 4, 0, 2)
    };

    private TextBox CreateTextBox(string text, string automationId)
    {
        var tb = new TextBox
        {
            Text = text,
            Background = Res("BgInput", FallbackInput),
            Foreground = Res("TextPrimary", FallbackText),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            CaretBrush = Brushes.White,
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 1, 0, 4)
        };
        AutomationProperties.SetAutomationId(tb, automationId);
        return tb;
    }
}
