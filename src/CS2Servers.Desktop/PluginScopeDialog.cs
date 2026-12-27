using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Extensions;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed record ScopeInstanceOption(
    string InstanceId,
    string InstanceName,
    bool IsActive,
    bool IsCurrentlyAssigned);

public sealed class PluginScopeDialog : Window
{
    private static readonly Brush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = Freeze(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackBorder = Freeze(0x26, 0x33, 0x44);
    private static readonly Brush FallbackAccent = Freeze(0x5E, 0xEA, 0xD4);
    private static readonly Brush FallbackText = Freeze(0xF1, 0xF5, 0xF9);
    private static readonly Brush FallbackSecondary = Freeze(0x94, 0xA3, 0xB8);
    private static readonly Brush FallbackWarning = Freeze(0xFB, 0xBF, 0x24);
    private static readonly Brush FallbackSuccess = Freeze(0x34, 0xD3, 0x99);

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private readonly InstalledPluginInfo plugin;
    private readonly IReadOnlyList<ScopeInstanceOption> instanceOptions;
    private readonly IReadOnlyList<FrameworkStatus> frameworks;

    private readonly RadioButton globalRadio;
    private readonly RadioButton perInstanceRadio;
    private readonly Border instancesCard;
    private readonly List<(ScopeInstanceOption Option, CheckBox Box)> checkBoxes = [];
    private readonly TextBlock impactSummaryText;
    private readonly TextBlock depsWarningText;
    private readonly Button confirmBtn;

    public PluginScopeSelection? SelectedScope { get; private set; }

    public PluginScopeDialog(
        Window? owner,
        InstalledPluginInfo plugin,
        IReadOnlyList<ScopeInstanceOption> instanceOptions,
        IReadOnlyList<FrameworkStatus> frameworks)
    {
        this.plugin = plugin;
        this.instanceOptions = instanceOptions;
        this.frameworks = frameworks;

        if (owner is not null) Owner = owner;
        Title = plugin.IsLegacyUnmigrated
            ? $"Migrar âmbito do plugin · {plugin.Name}"
            : $"Âmbito do plugin · {plugin.Name}";
        Width = 560;
        Height = 560;
        MinWidth = 440;
        MinHeight = 420;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        var headerNote = plugin.IsLegacyUnmigrated
            ? $"'{plugin.Name}' foi instalado antes do suporte a âmbito (Legado · base partilhada). " +
              "Ao migrar para 'Por instância', ficheiros e configurações são copiados de forma independente para as instâncias selecionadas e a cópia partilhada é removida (com backup) para não carregar noutros servidores."
            : $"Escolha onde '{plugin.Name}' deve estar instalado e ativo. As configurações de cada instância ficam isoladas e independentes.";

        globalRadio = new RadioButton
        {
            Content = "Global (todas as instâncias da base CS2 partilhada)",
            Foreground = Res("TextPrimary", FallbackText),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 6),
            IsChecked = plugin.Scope is PluginScopeKind.Global or PluginScopeKind.LegacyShared
        };
        AutomationProperties.SetAutomationId(globalRadio, "ScopeDialogGlobalRadio");

        perInstanceRadio = new RadioButton
        {
            Content = "Por instância (selecionar um ou mais servidores específicos)",
            Foreground = Res("TextPrimary", FallbackText),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 2, 0, 6),
            IsChecked = plugin.Scope == PluginScopeKind.PerInstance
        };
        AutomationProperties.SetAutomationId(perInstanceRadio, "ScopeDialogPerInstanceRadio");

        globalRadio.Checked += (_, _) => UpdateState();
        perInstanceRadio.Checked += (_, _) => UpdateState();

        var instStack = new StackPanel();
        foreach (var opt in instanceOptions)
        {
            string stateSuffix = opt.IsActive ? " · Ativo" : " · Parado";
            var cb = new CheckBox
            {
                Content = $"{opt.InstanceName} ({opt.InstanceId}){stateSuffix}",
                Foreground = Res("TextPrimary", FallbackText),
                IsChecked = opt.IsCurrentlyAssigned,
                Margin = new Thickness(0, 3, 0, 3)
            };
            cb.Checked += (_, _) => UpdateState();
            cb.Unchecked += (_, _) => UpdateState();
            checkBoxes.Add((opt, cb));
            instStack.Children.Add(cb);
        }

        if (instanceOptions.Count == 0)
        {
            instStack.Children.Add(new TextBlock
            {
                Text = "Nenhuma instância configurada neste perfil V2.",
                Foreground = Res("TextSecondary", FallbackSecondary),
                FontSize = 12
            });
        }

        instancesCard = WrapCard("Instâncias atribuídas", instStack);

        depsWarningText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        };
        impactSummaryText = new TextBlock
        {
            FontSize = 12,
            Foreground = Res("TextSecondary", FallbackSecondary),
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetAutomationId(impactSummaryText, "ScopeDialogImpactText");

        var impactCard = WrapCard("Dependências e servidores afetados", depsWarningText, impactSummaryText);

        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = headerNote,
            FontSize = 12.5,
            Foreground = Res("TextSecondary", FallbackSecondary),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        body.Children.Add(WrapCard("Modo de âmbito", globalRadio, perInstanceRadio));
        body.Children.Add(instancesCard);
        body.Children.Add(impactCard);

        var cancelBtn = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(14, 7, 14, 7) };
        confirmBtn = new Button
        {
            Content = plugin.IsLegacyUnmigrated ? "Migrar âmbito" : "Guardar âmbito",
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(8, 0, 0, 0)
        };
        if (TryFindResource("PrimaryButton") is Style primaryStyle)
            confirmBtn.Style = primaryStyle;
        AutomationProperties.SetAutomationId(confirmBtn, "ScopeDialogConfirmBtn");
        confirmBtn.Click += (_, _) => ConfirmSelection();

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        footer.Children.Add(cancelBtn);
        footer.Children.Add(confirmBtn);

        var root = new DockPanel { Margin = new Thickness(18) };
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        UpdateState();
    }

    private Border WrapCard(string title, params UIElement[] children)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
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

    private void UpdateState()
    {
        bool isPerInst = perInstanceRadio.IsChecked == true;
        instancesCard.Visibility = isPerInst ? Visibility.Visible : Visibility.Collapsed;

        var selectedIds = checkBoxes.Where(x => x.Box.IsChecked == true).Select(x => x.Option.InstanceId).ToArray();
        var allIds = instanceOptions.Select(o => o.InstanceId).ToArray();
        var activeIds = instanceOptions.Where(o => o.IsActive).Select(o => o.InstanceId).ToArray();

        // For PerInstance -> PerInstance, only added/removed instances need restart; unchanged ones are untouched.
        string[] impactIds;
        if (isPerInst && plugin.Scope == PluginScopeKind.PerInstance)
        {
            var currentSet = instanceOptions.Where(o => o.IsCurrentlyAssigned).Select(o => o.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var selectedSet = selectedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            impactIds = selectedIds.Where(id => !currentSet.Contains(id))
                .Concat(currentSet.Where(id => !selectedSet.Contains(id)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        else
        {
            impactIds = selectedIds;
        }

        var report = PluginManagerService.EvaluateScopeImpact(
            frameworks,
            isPerInst ? PluginScopeKind.PerInstance : PluginScopeKind.Global,
            impactIds,
            allIds,
            activeIds);

        depsWarningText.Text = report.Dependencies.SummaryText;
        depsWarningText.Foreground = report.Dependencies.AllSatisfied ? FallbackSuccess : FallbackWarning;
        impactSummaryText.Text = isPerInst && selectedIds.Length == 0
            ? "Selecione pelo menos uma instância."
            : report.Summary;

        confirmBtn.IsEnabled = !isPerInst || selectedIds.Length > 0;
    }

    private void ConfirmSelection()
    {
        if (perInstanceRadio.IsChecked == true)
        {
            var ids = checkBoxes.Where(x => x.Box.IsChecked == true).Select(x => x.Option.InstanceId).ToArray();
            if (ids.Length == 0)
            {
                MessageBox.Show(this, "Selecione pelo menos uma instância.", "Âmbito inválido", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SelectedScope = PluginScopeSelection.ForInstances(ids);
        }
        else
        {
            SelectedScope = PluginScopeSelection.Global;
        }
        DialogResult = true;
    }
}
