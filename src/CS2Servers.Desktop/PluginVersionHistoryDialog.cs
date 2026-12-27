using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Extensions;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed class PluginVersionHistoryDialog : Window
{
    private readonly InstalledPluginInfo plugin;
    private readonly TextBox repoBox = new() { Margin = new Thickness(0, 4, 8, 0) };
    private readonly ComboBox policyCombo = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly TextBox pinnedVersionBox = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly CheckBox preCheck = new() { Content = "Permitir pré-releases nas verificações", Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 8) };
    private readonly ListBox historyList = new() { MinHeight = 140, MaxHeight = 210 };
    private readonly Button restoreBtn = new() { Content = "Restaurar versão selecionada", Padding = new Thickness(12, 6, 12, 6), IsEnabled = false };

    public string? AssociatedRepositoryInput { get; private set; }
    public PluginUpdatePolicy? UpdatedPolicy { get; private set; }
    public bool UpdatedIncludePrereleases { get; private set; }
    public string? UpdatedPinnedVersion { get; private set; }
    public PluginVersionHistoryEntry? RestoreRequestedVersion { get; private set; }

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = Freeze(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackInput = Freeze(0x0E, 0x16, 0x22);
    private static readonly Brush FallbackBorder = Freeze(0x26, 0x33, 0x44);
    private static readonly Brush FallbackAccent = Freeze(0x5E, 0xEA, 0xD4);
    private static readonly Brush FallbackText = Freeze(0xF1, 0xF5, 0xF9);
    private static readonly Brush FallbackSecondary = Freeze(0x94, 0xA3, 0xB8);

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    public PluginVersionHistoryDialog(Window? owner, InstalledPluginInfo plugin)
    {
        this.plugin = plugin;
        if (owner is not null) Owner = owner;
        Title = $"Detalhes e histórico · {plugin.Name}";
        Width = 640;
        Height = 620;
        MinWidth = 460;
        MinHeight = 440;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        AutomationProperties.SetAutomationId(repoBox, "HistoryRepoInputBox");
        AutomationProperties.SetAutomationId(historyList, "PluginHistoryVersionsList");
        AutomationProperties.SetAutomationId(restoreBtn, "HistoryRestoreVersionBtn");

        var detailsText = new TextBlock
        {
            Text = $"Nome: {plugin.Name}\n" +
                   $"Âmbito: {plugin.ScopeDisplayLabel}\n" +
                   $"Autor: {plugin.Author} · Framework: {plugin.Framework}\n" +
                   $"Versão principal (release): {plugin.DisplayVersion}\n" +
                   $"Versão interna da DLL: {plugin.InternalDllVersion ?? "—"}\n" +
                   $"Última versão disponível: {plugin.LatestAvailableVersion ?? "Não verificada"}\n" +
                   $"Asset utilizado: {plugin.AssetUsed ?? "—"}\n" +
                   $"SHA-256 do pacote: {plugin.PackageSha256 ?? "—"}\n" +
                   $"Instalado em: {(plugin.InstalledAtUtc?.LocalDateTime.ToString("g") ?? "—")} · " +
                   $"Última verificação: {(plugin.LastCheckedUtc?.LocalDateTime.ToString("g") ?? "Nunca")}\n" +
                   $"Dependências: {(plugin.Dependencies.Count == 0 ? "—" : string.Join(", ", plugin.Dependencies))}",
            FontSize = 12,
            Foreground = FallbackSecondary,
            TextWrapping = TextWrapping.Wrap
        };

        repoBox.Text = plugin.GitHubRepository ?? "";
        var assocBtn = new Button { Content = "Associar / atualizar origem", Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(0, 4, 6, 0) };
        var openGitBtn = new Button
        {
            Content = "Abrir GitHub",
            Padding = new Thickness(11, 6, 11, 6),
            Margin = new Thickness(0, 4, 0, 0),
            IsEnabled = !string.IsNullOrWhiteSpace(plugin.OfficialRepoUrl ?? plugin.GitHubRepository)
        };
        if (TryFindResource("PrimaryButton") is Style primaryStyle)
        {
            assocBtn.Style = primaryStyle;
            restoreBtn.Style = primaryStyle;
        }
        AutomationProperties.SetAutomationId(assocBtn, "HistoryAssociateRepoBtn");

        assocBtn.Click += (_, _) =>
        {
            AssociatedRepositoryInput = repoBox.Text.Trim();
            DialogResult = true;
        };
        openGitBtn.Click += (_, _) =>
        {
            string? url = plugin.OfficialRepoUrl ?? (plugin.GitHubRepository is not null ? $"https://github.com/{plugin.GitHubRepository}" : null);
            if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        };

        var repoRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(openGitBtn, Dock.Right);
        DockPanel.SetDock(assocBtn, Dock.Right);
        repoRow.Children.Add(openGitBtn);
        repoRow.Children.Add(assocBtn);
        repoRow.Children.Add(repoBox);

        policyCombo.Items.Add(new ComboBoxItem { Tag = PluginUpdatePolicy.Manual, Content = "Atualização manual" });
        policyCombo.Items.Add(new ComboBoxItem { Tag = PluginUpdatePolicy.Automatic, Content = "Atualização automática" });
        policyCombo.Items.Add(new ComboBoxItem { Tag = PluginUpdatePolicy.Pinned, Content = "Versão fixa" });
        policyCombo.SelectedIndex = plugin.UpdatePolicy switch
        {
            PluginUpdatePolicy.Automatic => 1,
            PluginUpdatePolicy.Pinned => 2,
            _ => 0
        };
        pinnedVersionBox.Text = plugin.PinnedVersion ?? plugin.DisplayVersion;
        pinnedVersionBox.IsEnabled = plugin.UpdatePolicy == PluginUpdatePolicy.Pinned;
        policyCombo.SelectionChanged += (_, _) =>
        {
            bool isPin = (policyCombo.SelectedItem as ComboBoxItem)?.Tag is PluginUpdatePolicy p && p == PluginUpdatePolicy.Pinned;
            pinnedVersionBox.IsEnabled = isPin;
        };
        preCheck.IsChecked = plugin.IncludePrereleases;

        var savePolicyBtn = new Button { Content = "Guardar política", Padding = new Thickness(11, 6, 11, 6), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(savePolicyBtn, "HistorySavePolicyBtn");
        savePolicyBtn.Click += (_, _) =>
        {
            UpdatedPolicy = (policyCombo.SelectedItem as ComboBoxItem)?.Tag is PluginUpdatePolicy p ? p : PluginUpdatePolicy.Manual;
            UpdatedIncludePrereleases = preCheck.IsChecked == true;
            UpdatedPinnedVersion = UpdatedPolicy == PluginUpdatePolicy.Pinned ? pinnedVersionBox.Text.Trim() : null;
            DialogResult = true;
        };

        historyList.Background = Res("BgInput", FallbackInput);
        historyList.BorderBrush = Res("BorderDefault", FallbackBorder);
        historyList.BorderThickness = new Thickness(1);
        historyList.Foreground = Res("TextPrimary", FallbackText);

        var historyEntries = plugin.VersionHistory?.OrderByDescending(h => h.InstalledAtUtc).ToArray() ?? [];
        foreach (var entry in historyEntries)
        {
            bool backupOk = !string.IsNullOrWhiteSpace(entry.BackupDirectory) && Directory.Exists(entry.BackupDirectory);
            string hashShort = !string.IsNullOrWhiteSpace(entry.PackageSha256) && entry.PackageSha256.Length >= 12 ? entry.PackageSha256[..12] + "…" : "—";
            historyList.Items.Add(new ListBoxItem
            {
                Tag = entry,
                Foreground = FallbackText,
                Content = $"v{entry.ReleaseVersion} · {entry.InstalledAtUtc.LocalDateTime:g} · {entry.AssetName ?? entry.SourceReference} · SHA {hashShort} · {(backupOk ? "Backup pronto" : "Sem snapshot")}"
            });
        }
        if (historyEntries.Length == 0)
            historyList.Items.Add(new ListBoxItem { IsEnabled = false, Foreground = FallbackSecondary, Content = "Sem versões anteriores gravadas ainda (os backups são criados automaticamente ao atualizar)." });

        historyList.SelectionChanged += (_, _) =>
        {
            if (historyList.SelectedItem is ListBoxItem { Tag: PluginVersionHistoryEntry e })
                restoreBtn.IsEnabled = !string.IsNullOrWhiteSpace(e.BackupDirectory) && Directory.Exists(e.BackupDirectory);
            else
                restoreBtn.IsEnabled = false;
        };

        restoreBtn.Click += (_, _) =>
        {
            if (historyList.SelectedItem is not ListBoxItem { Tag: PluginVersionHistoryEntry entry }) return;
            RestoreRequestedVersion = entry;
            DialogResult = true;
        };

        var closeBtn = new Button { Content = "Fechar", IsCancel = true, Padding = new Thickness(14, 7, 14, 7) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        footer.Children.Add(closeBtn);

        var body = new StackPanel();
        body.Children.Add(WrapCard("Ficha técnica do plugin", detailsText));
        body.Children.Add(WrapCard("Repositório GitHub associado",
            new TextBlock { Text = "Associe manualmente um repositório GitHub (não há associação automática apenas por semelhança de nome).", FontSize = 11.5, Foreground = FallbackSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) },
            repoRow));
        body.Children.Add(WrapCard("Preferência individual de atualização",
            policyCombo,
            new TextBlock { Text = "Versão fixada (quando política = Versão fixa):", FontSize = 11.5, Foreground = FallbackSecondary },
            pinnedVersionBox,
            preCheck,
            savePolicyBtn));
        body.Children.Add(WrapCard("Histórico de versões e restauro rápido", historyList, new StackPanel { Margin = new Thickness(0, 8, 0, 0), Children = { restoreBtn } }));

        var root = new DockPanel { Margin = new Thickness(18) };
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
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
        foreach (var c in children) sp.Children.Add(c);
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
}
