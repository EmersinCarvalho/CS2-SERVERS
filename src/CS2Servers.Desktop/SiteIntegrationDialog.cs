using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core.Integrations;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed record IntegrationInstanceOption(string InstanceId, string InstanceName, int Port);

public sealed class SiteIntegrationDialog : Window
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

    private readonly SiteIntegrationDto? existing;
    private readonly TextBox nameBox;
    private readonly TextBox urlBox;
    private readonly TextBox installIdBox;
    private readonly PasswordBox credentialBox;
    private readonly ComboBox healthRuleBox;
    private readonly TextBox intervalBox;
    private readonly CheckBox enabledCheck;
    private readonly List<(IntegrationInstanceOption Option, CheckBox PublishCheck, TextBox SiteIdBox, TextBlock ErrorText)> mappingRows = [];
    private readonly TextBlock validationText;

    public SaveSiteIntegrationRequest? ResultRequest { get; private set; }

    public SiteIntegrationDialog(
        Window? owner,
        IReadOnlyList<IntegrationInstanceOption> availableInstances,
        SiteIntegrationDto? existing = null,
        string? suggestedName = null,
        string? suggestedUrl = null)
    {
        this.existing = existing;
        if (owner is not null) Owner = owner;
        Title = existing is null
            ? $"Adicionar integração · {suggestedName ?? "Dotrak"}"
            : $"Editar integração · {existing.Name}";

        var workArea = SystemParameters.WorkArea;
        Width = Math.Max(580, Math.Min(700, workArea.Width - 48));
        Height = Math.Max(520, Math.Min(680, workArea.Height - 48));
        MinWidth = 520;
        MinHeight = 440;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        nameBox = CreateTextBox(existing?.Name ?? suggestedName ?? "Dotrak", "SiteDlgNameBox");
        urlBox = CreateTextBox(existing?.ApiUrl ?? suggestedUrl ?? "https://api.mixcs2.pt/api/integrations/cs2-servers/sync", "SiteDlgUrlBox");
        installIdBox = CreateTextBox(
            existing?.InstallationId ?? $"cs2v2-{Environment.MachineName.ToLowerInvariant()}",
            "SiteDlgInstallIdBox");
        credentialBox = new PasswordBox
        {
            Background = Res("BgInput", FallbackInput),
            Foreground = Res("TextPrimary", FallbackText),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            CaretBrush = Brushes.White,
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 3, 0, 4)
        };
        AutomationProperties.SetAutomationId(credentialBox, "SiteDlgCredentialBox");

        healthRuleBox = new ComboBox
        {
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 3, 0, 8)
        };
        healthRuleBox.Items.Add(new ComboBoxItem { Content = "CS2 pronto + IP público válido (padrão)", Tag = SitePublishHealthRule.RequireCs2ReadyAndPublicIp });
        healthRuleBox.Items.Add(new ComboBoxItem { Content = "Exigir acessibilidade externa confirmada (estrito)", Tag = SitePublishHealthRule.RequireExternalReachabilityConfirmed });
        healthRuleBox.SelectedIndex = existing?.HealthRule == SitePublishHealthRule.RequireExternalReachabilityConfirmed ? 1 : 0;
        AutomationProperties.SetAutomationId(healthRuleBox, "SiteDlgHealthRuleBox");

        intervalBox = CreateTextBox((existing?.HeartbeatIntervalSeconds ?? 60).ToString(), "SiteDlgIntervalBox");
        enabledCheck = new CheckBox
        {
            Content = "Ativar sincronização automática após guardar",
            Foreground = Res("TextPrimary", FallbackText),
            IsChecked = existing is null || (existing.Enabled && !existing.IsPaused),
            Margin = new Thickness(0, 6, 0, 2)
        };

        var connStack = new StackPanel();
        connStack.Children.Add(Label("Nome do site"));
        connStack.Children.Add(nameBox);
        connStack.Children.Add(Label("URL HTTPS da API"));
        connStack.Children.Add(urlBox);
        connStack.Children.Add(Label("ID desta instalação (enviado em X-CS2-Installation-Id)"));
        connStack.Children.Add(installIdBox);
        connStack.Children.Add(Label(existing?.HasCredential == true
            ? "Nova credencial Bearer (deixe vazio para manter a atual protegida por DPAPI)"
            : "Credencial Bearer da API (protegida localmente por DPAPI CurrentUser)"));
        connStack.Children.Add(credentialBox);
        connStack.Children.Add(new TextBlock
        {
            Text = existing?.HasCredential == true
                ? "Credencial atual guardada com proteção DPAPI. Nunca é exibida novamente."
                : "A credencial nunca é gravada em texto simples nem incluída em logs ou exportações.",
            Foreground = Res("TextSecondary", FallbackSecondary),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        });

        var policyStack = new StackPanel();
        policyStack.Children.Add(Label("Regra de saúde para publicar Online"));
        policyStack.Children.Add(healthRuleBox);
        policyStack.Children.Add(Label("Intervalo de confirmação periódica / heartbeat (15–300 segundos)"));
        policyStack.Children.Add(intervalBox);
        policyStack.Children.Add(enabledCheck);

        var existingMaps = existing?.Mappings.ToDictionary(m => m.ManagerInstanceId, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, SiteInstanceMappingDto>(StringComparer.OrdinalIgnoreCase);

        var mapStack = new StackPanel();
        if (availableInstances.Count == 0)
        {
            mapStack.Children.Add(new TextBlock
            {
                Text = "Nenhuma instância configurada neste perfil V2. Crie instâncias primeiro para associar ao Dotrak.",
                Foreground = Res("TextSecondary", FallbackSecondary),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
        }
        else
        {
            mapStack.Children.Add(new TextBlock
            {
                Text = "Copie o ID de integração de 4 dígitos (1000–9999) de um servidor Automático em Dotrak → Rede → Servidores. Servidores Manuais ou Arquivados não aceitam sincronização.",
                Foreground = Res("TextSecondary", FallbackSecondary),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            });

            var hdr = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            hdr.Children.Add(new TextBlock { Text = "Instância (Nome · ID interno · Porta)", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Res("TextSecondary", FallbackSecondary) });
            var rightHdr = new TextBlock { Text = "ID Dotrak (1000–9999)", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Res("TextSecondary", FallbackSecondary) };
            Grid.SetColumn(rightHdr, 1);
            hdr.Children.Add(rightHdr);
            mapStack.Children.Add(hdr);

            foreach (var inst in availableInstances)
            {
                existingMaps.TryGetValue(inst.InstanceId, out var prev);
                var rowContainer = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });

                var labelStack = new StackPanel();
                labelStack.Children.Add(new TextBlock
                {
                    Text = inst.InstanceName,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Res("TextPrimary", FallbackText)
                });
                labelStack.Children.Add(new TextBlock
                {
                    Text = $"{inst.InstanceId} · Porta {inst.Port}",
                    FontSize = 11,
                    FontFamily = new FontFamily("Consolas"),
                    Foreground = Res("TextSecondary", FallbackSecondary)
                });

                var cb = new CheckBox
                {
                    Content = labelStack,
                    Foreground = Res("TextPrimary", FallbackText),
                    IsChecked = prev?.Enabled ?? false,
                    VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetAutomationId(cb, $"SiteDlgEnable_{inst.InstanceId}");

                var idPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
                var idBox = CreateTextBox(prev is not null && prev.SiteServerId > 0 ? prev.SiteServerId.ToString() : string.Empty, $"SiteDlgMap_{inst.InstanceId}");
                idBox.Width = 84;
                idBox.MaxLength = 4;
                idBox.FontFamily = new FontFamily("Consolas");
                idBox.FontWeight = FontWeights.SemiBold;
                idBox.Margin = new Thickness(0);
                idBox.ToolTip = "ID Dotrak de 4 dígitos (1000–9999)";
                idBox.IsEnabled = cb.IsChecked == true;
                idPanel.Children.Add(idBox);
                idPanel.Children.Add(new TextBlock
                {
                    Text = "1000–9999",
                    FontSize = 10,
                    Foreground = Res("TextSecondary", FallbackSecondary),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                });
                Grid.SetColumn(idPanel, 1);

                var errText = new TextBlock
                {
                    Foreground = Res("StatusError", FallbackError),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(24, 3, 0, 0),
                    Visibility = Visibility.Collapsed
                };
                AutomationProperties.SetAutomationId(errText, $"SiteDlgMapError_{inst.InstanceId}");

                cb.Checked += (_, _) => { idBox.IsEnabled = true; ValidateMappingsInline(); };
                cb.Unchecked += (_, _) => { idBox.IsEnabled = false; ValidateMappingsInline(); };
                idBox.TextChanged += (_, _) => ValidateMappingsInline();

                row.Children.Add(cb);
                row.Children.Add(idPanel);
                rowContainer.Children.Add(row);
                rowContainer.Children.Add(errText);
                mapStack.Children.Add(rowContainer);
                mappingRows.Add((inst, cb, idBox, errText));
            }
        }

        validationText = new TextBlock
        {
            Foreground = Res("StatusWarning", FallbackWarning),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = Visibility.Collapsed
        };

        var body = new StackPanel();
        body.Children.Add(Card("Ligação e credencial", connStack));
        body.Children.Add(Card("Política de publicação", policyStack));
        body.Children.Add(Card("Correspondência de instâncias", mapStack));
        body.Children.Add(validationText);

        var cancelBtn = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(14, 7, 14, 7) };
        var saveBtn = new Button { Content = "Guardar integração", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0) };
        if (TryFindResource("PrimaryButton") is Style primaryStyle)
            saveBtn.Style = primaryStyle;
        AutomationProperties.SetAutomationId(saveBtn, "SiteDlgSaveBtn");
        saveBtn.Click += (_, _) => TrySubmit();

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        footer.Children.Add(cancelBtn);
        footer.Children.Add(saveBtn);

        var root = new DockPanel { Margin = new Thickness(18) };
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        ValidateMappingsInline();
    }

    private TextBlock Label(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = Res("TextSecondary", FallbackSecondary),
        Margin = new Thickness(0, 2, 0, 1)
    };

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

    private void ShowError(string msg)
    {
        validationText.Text = msg;
        validationText.Visibility = Visibility.Visible;
    }

    internal IReadOnlyDictionary<string, string> ValidateMappingsInline()
    {
        var rowErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parsedIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var enabledById = new Dictionary<int, List<string>>();
        var allValidById = new Dictionary<int, List<string>>();

        foreach (var (opt, cb, idBox, _) in mappingRows)
        {
            bool enabled = cb.IsChecked == true;
            string raw = idBox.Text.Trim();

            if (enabled)
            {
                if (!SiteIntegrationIdValidator.TryParseStrict(raw, out int parsed, out string? err))
                {
                    rowErrors[opt.InstanceId] = err ?? "ID Dotrak inválido.";
                    continue;
                }
                parsedIds[opt.InstanceId] = parsed;
                if (!enabledById.TryGetValue(parsed, out var el))
                {
                    el = [];
                    enabledById[parsed] = el;
                }
                el.Add(opt.InstanceId);

                if (!allValidById.TryGetValue(parsed, out var al))
                {
                    al = [];
                    allValidById[parsed] = al;
                }
                al.Add(opt.InstanceId);
            }
            else if (!string.IsNullOrEmpty(raw) && SiteIntegrationIdValidator.TryParseStrict(raw, out int parsedDisabled, out _))
            {
                parsedIds[opt.InstanceId] = parsedDisabled;
                if (!allValidById.TryGetValue(parsedDisabled, out var al))
                {
                    al = [];
                    allValidById[parsedDisabled] = al;
                }
                al.Add(opt.InstanceId);
            }
        }

        foreach (var (siteId, ids) in enabledById)
        {
            if (ids.Count <= 1) continue;
            foreach (string id in ids)
                rowErrors[id] = $"ID Dotrak {siteId} duplicado nesta integração.";
        }

        foreach (var (siteId, ids) in allValidById)
        {
            if (ids.Count <= 1) continue;
            foreach (string id in ids)
            {
                if (!rowErrors.ContainsKey(id))
                    rowErrors[id] = $"ID Dotrak {siteId} duplicado nesta integração.";
            }
        }

        var errorBorder = Res("StatusError", FallbackError);
        var defaultBorder = Res("BorderDefault", FallbackBorder);

        foreach (var (opt, _, idBox, errText) in mappingRows)
        {
            if (rowErrors.TryGetValue(opt.InstanceId, out string? msg))
            {
                errText.Text = msg;
                errText.Visibility = Visibility.Visible;
                idBox.BorderBrush = errorBorder;
            }
            else
            {
                errText.Text = string.Empty;
                errText.Visibility = Visibility.Collapsed;
                idBox.BorderBrush = defaultBorder;
            }
        }

        return rowErrors;
    }

    internal void TrySubmitForTest() => TrySubmit();

    private void TrySubmit()
    {
        validationText.Visibility = Visibility.Collapsed;
        string name = nameBox.Text.Trim();
        string url = urlBox.Text.Trim();
        string installId = installIdBox.Text.Trim();
        string newSecret = credentialBox.Password.Trim();

        if (string.IsNullOrWhiteSpace(name))
        {
            ShowError("Informe o nome do site.");
            return;
        }
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            ShowError("Apenas URLs HTTPS são permitidas.");
            return;
        }
        if (existing is null && string.IsNullOrWhiteSpace(newSecret))
        {
            ShowError("Informe a credencial Bearer da API.");
            return;
        }
        if (!int.TryParse(intervalBox.Text.Trim(), out int interval) || interval is < 15 or > 300)
        {
            ShowError("O intervalo de confirmação deve estar entre 15 e 300 segundos.");
            return;
        }

        var inlineErrors = ValidateMappingsInline();
        if (inlineErrors.Count > 0)
        {
            ShowError("Corrija os erros nos IDs Dotrak destacados antes de guardar.");
            return;
        }

        var mappings = new List<SiteInstanceMappingInput>();
        foreach (var (opt, cb, idBox, _) in mappingRows)
        {
            bool enabled = cb.IsChecked == true;
            int siteId = 0;
            if (SiteIntegrationIdValidator.TryParseStrict(idBox.Text.Trim(), out int parsed, out _))
                siteId = parsed;
            else if (int.TryParse(idBox.Text.Trim(), out int rawParsed) && rawParsed > 0)
                siteId = rawParsed;
            mappings.Add(new SiteInstanceMappingInput(opt.InstanceId, siteId, enabled));
        }

        var rule = (healthRuleBox.SelectedItem as ComboBoxItem)?.Tag is SitePublishHealthRule r
            ? r
            : SitePublishHealthRule.RequireCs2ReadyAndPublicIp;
        bool active = enabledCheck.IsChecked == true;

        ResultRequest = new SaveSiteIntegrationRequest(
            existing?.Id,
            name,
            url,
            installId,
            string.IsNullOrWhiteSpace(newSecret) ? null : newSecret,
            Enabled: true,
            IsPaused: !active,
            HealthRule: rule,
            HeartbeatIntervalSeconds: interval,
            Mappings: mappings);

        DialogResult = true;
    }
}
