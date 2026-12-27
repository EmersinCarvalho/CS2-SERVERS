using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Extensions;
using CS2Servers.Desktop.Services;
using Microsoft.Win32;

namespace CS2Servers.Desktop;

public sealed class PluginImportDialog : Window
{
    private readonly PluginManagerService pluginService;
    private readonly Func<IReadOnlyList<FrameworkStatus>> getFrameworks;
    private readonly Func<CancellationToken, Task<IReadOnlyList<FrameworkStatus>>>? repairDependenciesAsync;

    private readonly TextBox sourceBox = new() { Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 4, 8, 0) };
    private readonly CheckBox includePreCheck = new() { Content = "Permitir pré-releases (alpha / beta / rc)", Foreground = Brushes.White, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Button analyzeBtn = new() { Content = "Analisar origem", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 4, 6, 0) };
    private readonly Button browseZipBtn = new() { Content = "ZIP local…", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 4, 0, 0) };

    private readonly TextBlock statusBannerText = new() { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock repoMetaText = new() { FontSize = 12, Foreground = FallbackSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock reasonText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

    private readonly Border suggestionCard;
    private readonly TextBlock suggestionReasonText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Button useSuggestedBtn = new() { Content = "Usar repositório sugerido", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };

    private readonly Border releaseCard;
    private readonly ComboBox releaseCombo = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly ComboBox updatePolicyCombo = new() { Margin = new Thickness(0, 4, 0, 0) };

    private readonly TextBlock depsStatusText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock depsDetailText = new() { FontSize = 11.5, Foreground = FallbackSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly Button repairDepsBtn = new() { Content = "Instalar / reparar dependências", Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };

    private readonly RadioButton scopeGlobalRadio = new() { Content = "Global (todas as instâncias da base partilhada)", Foreground = Brushes.White, IsChecked = true, Margin = new Thickness(0, 2, 0, 4) };
    private readonly RadioButton scopePerInstRadio = new() { Content = "Por instância (ficheiros e configs isolados)", Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 4) };
    private readonly StackPanel scopeInstancesPanel = new() { Margin = new Thickness(20, 2, 0, 4), Visibility = Visibility.Collapsed };
    private readonly TextBlock scopeImpactText = new() { FontSize = 11.5, Foreground = FallbackSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly List<(ScopeInstanceOption Option, CheckBox Box)> scopeChecks = [];
    private readonly IReadOnlyList<ScopeInstanceOption> availableInstances;

    private readonly Button installBtn = new() { Content = "Instalar plugin", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };

    private CancellationTokenSource? activeCts;
    private PluginInspectionResult? currentInspection;

    public PluginInspectionResult? AcceptedInspection { get; private set; }
    public GitHubReleaseSummary? SelectedRelease { get; private set; }
    public GitHubReleaseAssetInfo? SelectedAsset { get; private set; }
    public PluginUpdatePolicy SelectedUpdatePolicy { get; private set; } = PluginUpdatePolicy.Manual;
    public bool IncludePrereleases { get; private set; }
    public PluginScopeSelection SelectedScopeSelection { get; private set; } = PluginScopeSelection.Global;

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
    private static readonly Brush FallbackSuccess = Freeze(0x34, 0xD3, 0x99);
    private static readonly Brush FallbackWarning = Freeze(0xFB, 0xBF, 0x24);
    private static readonly Brush FallbackError = Freeze(0xF8, 0x71, 0x71);

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    public PluginImportDialog(
        Window? owner,
        PluginManagerService pluginService,
        Func<IReadOnlyList<FrameworkStatus>> getFrameworks,
        Func<CancellationToken, Task<IReadOnlyList<FrameworkStatus>>>? repairDependenciesAsync = null,
        string? initialSource = null,
        bool autoAnalyze = false,
        IReadOnlyList<ScopeInstanceOption>? instances = null)
    {
        this.pluginService = pluginService;
        this.getFrameworks = getFrameworks;
        this.repairDependenciesAsync = repairDependenciesAsync;
        availableInstances = instances ?? [];

        if (owner is not null) Owner = owner;
        Title = "Importar plugin — GitHub ou ZIP local";
        Width = 670;
        Height = 690;
        MinWidth = 480;
        MinHeight = 460;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        if (TryFindResource("PrimaryButton") is Style primaryStyle)
        {
            analyzeBtn.Style = primaryStyle;
            useSuggestedBtn.Style = primaryStyle;
            repairDepsBtn.Style = primaryStyle;
            installBtn.Style = primaryStyle;
        }

        AutomationProperties.SetAutomationId(sourceBox, "ImportSourceInputBox");
        AutomationProperties.SetAutomationId(includePreCheck, "ImportIncludePreCheck");
        AutomationProperties.SetAutomationId(analyzeBtn, "ImportAnalyzeBtn");
        AutomationProperties.SetAutomationId(statusBannerText, "ImportStatusBanner");
        AutomationProperties.SetAutomationId(reasonText, "ImportReasonText");
        AutomationProperties.SetAutomationId(useSuggestedBtn, "ImportUseSuggestedBtn");
        AutomationProperties.SetAutomationId(releaseCombo, "ImportReleaseCombo");
        AutomationProperties.SetAutomationId(updatePolicyCombo, "ImportUpdatePolicyCombo");
        AutomationProperties.SetAutomationId(depsStatusText, "ImportDependencyStatusText");
        AutomationProperties.SetAutomationId(repairDepsBtn, "ImportRepairDepsBtn");
        AutomationProperties.SetAutomationId(installBtn, "ImportConfirmInstallBtn");

        updatePolicyCombo.Items.Add(new ComboBoxItem { Tag = PluginUpdatePolicy.Manual, Content = "Manual (recomendado para origens novas)" });
        updatePolicyCombo.Items.Add(new ComboBoxItem { Tag = PluginUpdatePolicy.Automatic, Content = "Automática (quando autorizada)" });
        updatePolicyCombo.Items.Add(new ComboBoxItem { Tag = PluginUpdatePolicy.Pinned, Content = "Versão fixa (nunca atualizar automaticamente)" });
        updatePolicyCombo.SelectedIndex = 0;

        analyzeBtn.Click += async (_, _) => await AnalyzeAsync();
        browseZipBtn.Click += async (_, _) =>
        {
            var dlg = new OpenFileDialog { Title = "Selecionar pacote ZIP do plugin", Filter = "Arquivos ZIP (*.zip)|*.zip", AddToRecent = false };
            if (dlg.ShowDialog(this) == true)
            {
                sourceBox.Text = dlg.FileName;
                await AnalyzeAsync();
            }
        };
        useSuggestedBtn.Click += async (_, _) =>
        {
            if (currentInspection?.CompanionSuggestion is not { } s) return;
            sourceBox.Text = s.OfficialUrl;
            await AnalyzeAsync();
        };
        repairDepsBtn.Click += async (_, _) => await RepairDependenciesAsync();
        installBtn.Click += (_, _) => ConfirmInstall();
        releaseCombo.SelectionChanged += (_, _) => SyncSelectedRelease();

        var inputRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(browseZipBtn, Dock.Right);
        DockPanel.SetDock(analyzeBtn, Dock.Right);
        inputRow.Children.Add(browseZipBtn);
        inputRow.Children.Add(analyzeBtn);
        inputRow.Children.Add(sourceBox);

        var sourceCard = WrapCard(
            "1. Origem do plugin (URL GitHub, releases, asset .zip, 'autor/repo' ou ZIP local)",
            new TextBlock { Text = "Aceita: github.com/autor/repo(.git), /releases, /releases/latest, /releases/tag/<v>, asset .zip, autor/repo ou caminho .zip local.", FontSize = 11.5, Foreground = FallbackSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) },
            inputRow,
            includePreCheck);

        statusBannerText.Text = "Introduza um URL do GitHub ou selecione um ZIP e clique em 'Analisar origem'.";
        statusBannerText.Foreground = FallbackAccent;
        var inspectionCard = WrapCard(
            "2. Análise de compatibilidade e metadados",
            statusBannerText,
            repoMetaText,
            reasonText);

        var sugStack = new StackPanel();
        sugStack.Children.Add(new TextBlock { Text = "Associação verificada sugerida", FontWeight = FontWeights.SemiBold, Foreground = FallbackAccent, Margin = new Thickness(0, 0, 0, 4) });
        sugStack.Children.Add(suggestionReasonText);
        sugStack.Children.Add(useSuggestedBtn);
        suggestionCard = new Border
        {
            Background = Freeze(0x11, 0x26, 0x2C),
            BorderBrush = FallbackAccent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed,
            Child = sugStack
        };

        releaseCard = WrapCard(
            "3. Versão e política de atualização",
            new TextBlock { Text = "Release compatível selecionada:", FontSize = 12, Foreground = FallbackSecondary },
            releaseCombo,
            new TextBlock { Text = "Política de atualização automática:", FontSize = 12, Foreground = FallbackSecondary },
            updatePolicyCombo);
        releaseCard.Visibility = Visibility.Collapsed;

        var depsCard = WrapCard(
            "4. Verificação automática de dependências",
            depsStatusText,
            depsDetailText,
            repairDepsBtn);

        AutomationProperties.SetAutomationId(scopeGlobalRadio, "ImportScopeGlobalRadio");
        AutomationProperties.SetAutomationId(scopePerInstRadio, "ImportScopePerInstanceRadio");
        foreach (var opt in availableInstances)
        {
            var cb = new CheckBox
            {
                Content = $"{opt.InstanceName} ({opt.InstanceId}){(opt.IsActive ? " · Ativo" : " · Parado")}",
                Foreground = Res("TextPrimary", FallbackText),
                Margin = new Thickness(0, 2, 0, 2)
            };
            cb.Checked += (_, _) => UpdateScopeImpact();
            cb.Unchecked += (_, _) => UpdateScopeImpact();
            scopeChecks.Add((opt, cb));
            scopeInstancesPanel.Children.Add(cb);
        }
        if (availableInstances.Count == 0)
        {
            scopeInstancesPanel.Children.Add(new TextBlock
            {
                Text = "Nenhuma instância configurada neste perfil.",
                FontSize = 11.5,
                Foreground = FallbackSecondary
            });
        }
        scopeGlobalRadio.Checked += (_, _) => UpdateScopeImpact();
        scopePerInstRadio.Checked += (_, _) => UpdateScopeImpact();
        var scopeCard = WrapCard(
            "5. Âmbito de instalação",
            scopeGlobalRadio,
            scopePerInstRadio,
            scopeInstancesPanel,
            scopeImpactText);

        var form = new StackPanel();
        form.Children.Add(sourceCard);
        form.Children.Add(inspectionCard);
        form.Children.Add(suggestionCard);
        form.Children.Add(releaseCard);
        form.Children.Add(depsCard);
        form.Children.Add(scopeCard);
        UpdateScopeImpact();

        var cancelBtn = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(14, 7, 14, 7) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        footer.Children.Add(cancelBtn);
        footer.Children.Add(installBtn);

        var root = new DockPanel { Margin = new Thickness(18) };
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        RefreshDependenciesBanner();
        Closing += (_, _) => activeCts?.Cancel();

        if (!string.IsNullOrWhiteSpace(initialSource))
        {
            sourceBox.Text = initialSource;
            if (autoAnalyze)
                Loaded += async (_, _) => await AnalyzeAsync();
        }
    }

    private Border WrapCard(string title, params UIElement[] children)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            Foreground = Res("AccentPrimary", FallbackAccent),
            Margin = new Thickness(0, 0, 0, 6)
        });
        foreach (var child in children)
            sp.Children.Add(child);
        return new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Child = sp
        };
    }

    private void RefreshDependenciesBanner()
    {
        var report = PluginManagerService.EvaluateDependencies(getFrameworks());
        depsStatusText.Text = report.SummaryText;
        depsStatusText.Foreground = report.AllSatisfied ? FallbackSuccess : FallbackWarning;
        depsDetailText.Text = report.AllSatisfied
            ? $"CounterStrikeSharp {report.InstalledCssVersion ?? "presente"} · Metamod e gameinfo.gi validados."
            : "Ações disponíveis: " + string.Join(" · ", report.RepairActions) + ".";
        repairDepsBtn.Visibility = !report.AllSatisfied && repairDependenciesAsync is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async Task AnalyzeAsync()
    {
        activeCts?.Cancel();
        activeCts?.Dispose();
        activeCts = new CancellationTokenSource();
        var token = activeCts.Token;

        analyzeBtn.IsEnabled = false;
        installBtn.IsEnabled = false;
        suggestionCard.Visibility = Visibility.Collapsed;
        releaseCard.Visibility = Visibility.Collapsed;
        statusBannerText.Text = "A consultar metadados e compatibilidade…";
        statusBannerText.Foreground = FallbackAccent;
        repoMetaText.Text = "";
        reasonText.Text = "";

        try
        {
            IncludePrereleases = includePreCheck.IsChecked == true;
            var res = await pluginService.InspectSourceAsync(sourceBox.Text, IncludePrereleases, token);
            currentInspection = res;

            if (res.OfficialRepositoryUrl is not null || res.ProjectName is not null)
            {
                string cacheNote = res.FromHttpCache ? " (cache HTTP)" : "";
                repoMetaText.Text = $"Projeto: {res.ProjectName ?? "—"} · Autor: {res.Author ?? "—"} · Linguagem: {res.PrimaryLanguage ?? "—"}{cacheNote}\n{res.Description ?? ""}";
            }

            reasonText.Text = res.CompatibilityReason;

            if (res.IsCompatible)
            {
                statusBannerText.Text = res.Source.InputKind == PluginInputKind.LocalZip
                    ? "ZIP local válido para importação."
                    : $"Compatível — {res.SelectedRelease?.NormalizedVersion ?? "pacote ZIP"} pronto a instalar.";
                statusBannerText.Foreground = FallbackSuccess;

                releaseCombo.Items.Clear();
                foreach (var rel in res.AvailableReleases.Where(r => !r.IsDraft && r.HasCompatibleAsset && (IncludePrereleases || !r.IsPrerelease || r == res.SelectedRelease)))
                {
                    string date = rel.PublishedAtUtc.HasValue ? rel.PublishedAtUtc.Value.LocalDateTime.ToString("yyyy-MM-dd") : "—";
                    string preTag = rel.IsPrerelease ? " [Pré-release]" : "";
                    releaseCombo.Items.Add(new ComboBoxItem
                    {
                        Tag = rel,
                        Content = $"{rel.NormalizedVersion}{preTag} · {rel.PreferredAsset?.Name ?? "zip"} ({date})"
                    });
                }

                if (releaseCombo.Items.Count > 0)
                {
                    int idx = 0;
                    for (int i = 0; i < releaseCombo.Items.Count; i++)
                    {
                        if ((releaseCombo.Items[i] as ComboBoxItem)?.Tag as GitHubReleaseSummary == res.SelectedRelease)
                        {
                            idx = i;
                            break;
                        }
                    }
                    releaseCombo.SelectedIndex = idx;
                    releaseCard.Visibility = Visibility.Visible;
                }

                installBtn.IsEnabled = true;
                UpdateScopeImpact();
            }
            else
            {
                statusBannerText.Text = res.CompatibilityStatus switch
                {
                    PluginCompatibilityStatus.IncompatibleWebApp => "Incompatível — Aplicação Web (não é um plugin compilado)",
                    PluginCompatibilityStatus.IncompatibleSourceOnly => "Incompatível — Apenas código-fonte (sem release compilada)",
                    PluginCompatibilityStatus.IncompatibleNoAssets => "Incompatível — Sem pacote ZIP Windows compatível",
                    _ => "Origem inválida ou incompatível"
                };
                statusBannerText.Foreground = FallbackError;
                installBtn.IsEnabled = false;
            }

            if (res.CompanionSuggestion is { } sug)
            {
                suggestionReasonText.Text = $"Plugin CounterStrikeSharp compilado disponível em '{sug.Repository}'.\nURL verificado: {sug.OfficialUrl}";
                suggestionCard.Visibility = Visibility.Visible;
            }

            RefreshDependenciesBanner();
        }
        catch (OperationCanceledException)
        {
            statusBannerText.Text = "Análise cancelada.";
            statusBannerText.Foreground = FallbackWarning;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or ArgumentException)
        {
            statusBannerText.Text = "Não foi possível analisar a origem.";
            statusBannerText.Foreground = FallbackError;
            reasonText.Text = ex.Message;
        }
        finally
        {
            analyzeBtn.IsEnabled = true;
        }
    }

    private void SyncSelectedRelease()
    {
        if (releaseCombo.SelectedItem is ComboBoxItem { Tag: GitHubReleaseSummary rel })
        {
            SelectedRelease = rel;
            SelectedAsset = rel.PreferredAsset ?? currentInspection?.SelectedAsset;
        }
    }

    private async Task RepairDependenciesAsync()
    {
        if (repairDependenciesAsync is null) return;
        repairDepsBtn.IsEnabled = false;
        depsStatusText.Text = "A instalar / reparar dependências oficiais (Metamod / gameinfo.gi / CounterStrikeSharp)…";
        depsStatusText.Foreground = FallbackAccent;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await repairDependenciesAsync(cts.Token);
            RefreshDependenciesBanner();
        }
        catch (Exception ex)
        {
            depsStatusText.Text = $"Falha ao reparar dependências: {ex.Message}";
            depsStatusText.Foreground = FallbackError;
        }
        finally
        {
            repairDepsBtn.IsEnabled = true;
        }
    }

    private void UpdateScopeImpact()
    {
        bool isPerInst = scopePerInstRadio.IsChecked == true;
        scopeInstancesPanel.Visibility = isPerInst ? Visibility.Visible : Visibility.Collapsed;
        var selected = scopeChecks.Where(x => x.Box.IsChecked == true).Select(x => x.Option.InstanceId).ToArray();
        var allIds = availableInstances.Select(o => o.InstanceId).ToArray();
        var activeIds = availableInstances.Where(o => o.IsActive).Select(o => o.InstanceId).ToArray();
        var report = PluginManagerService.EvaluateScopeImpact(
            getFrameworks(),
            isPerInst ? PluginScopeKind.PerInstance : PluginScopeKind.Global,
            selected,
            allIds,
            activeIds);
        scopeImpactText.Text = isPerInst && selected.Length == 0
            ? "Selecione pelo menos uma instância."
            : report.Summary;
        installBtn.IsEnabled = currentInspection is { IsCompatible: true } && (!isPerInst || selected.Length > 0);
    }

    private void ConfirmInstall()
    {
        if (currentInspection is null || !currentInspection.IsCompatible) return;
        if (scopePerInstRadio.IsChecked == true)
        {
            var ids = scopeChecks.Where(x => x.Box.IsChecked == true).Select(x => x.Option.InstanceId).ToArray();
            if (ids.Length == 0)
            {
                MessageBox.Show(this, "Selecione pelo menos uma instância para o âmbito 'Por instância'.", "Âmbito inválido", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SelectedScopeSelection = PluginScopeSelection.ForInstances(ids);
        }
        else
        {
            SelectedScopeSelection = PluginScopeSelection.Global;
        }
        SyncSelectedRelease();
        SelectedRelease ??= currentInspection.SelectedRelease;
        SelectedAsset ??= currentInspection.SelectedAsset;
        SelectedUpdatePolicy = (updatePolicyCombo.SelectedItem as ComboBoxItem)?.Tag is PluginUpdatePolicy p ? p : PluginUpdatePolicy.Manual;
        IncludePrereleases = includePreCheck.IsChecked == true;
        AcceptedInspection = currentInspection;
        DialogResult = true;
    }
}
