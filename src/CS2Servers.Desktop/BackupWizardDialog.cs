using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Backups;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed class CreateBackupDialog : Window
{
    private readonly TextBox nameBox = new() { Text = "Backup V2", Margin = new Thickness(0, 4, 0, 8) };
    private readonly TextBox descBox = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly ComboBox modeCombo = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly ComboBox instanceCombo = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly StackPanel instancePanel = new() { Visibility = Visibility.Collapsed };
    private readonly ComboBox portabilityCombo = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly PasswordBox passBox = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly StackPanel passPanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox destBox = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly CheckBox protectedCheck = new() { Content = "Marcar como backup protegido contra remoção automática", Foreground = Brushes.White, Margin = new Thickness(0, 4, 0, 8) };

    private readonly CheckBox chkSettings = new() { Content = "Configurações gerais do gestor", IsChecked = true, Foreground = Brushes.White };
    private readonly CheckBox chkInstances = new() { Content = "Perfis e configurações das instâncias", IsChecked = true, Foreground = Brushes.White };
    private readonly CheckBox chkCfgs = new() { Content = "Configurações CFG dos servidores", IsChecked = true, Foreground = Brushes.White };
    private readonly CheckBox chkExtensions = new() { Content = "Frameworks, plugins e respetivas configurações", IsChecked = true, Foreground = Brushes.White };
    private readonly CheckBox chkMaps = new() { Content = "Biblioteca e rotações de mapas", IsChecked = true, Foreground = Brushes.White };
    private readonly CheckBox chkAutomations = new() { Content = "Automatizações e políticas de recuperação", IsChecked = true, Foreground = Brushes.White };
    private readonly CheckBox chkLogs = new() { Content = "Logs e históricos (opcional)", IsChecked = false, Foreground = Brushes.White };

    private static Brush Res(FrameworkElement fe, string key, Brush fallback) =>
        fe.TryFindResource(key) as Brush ?? fallback;

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    internal static readonly Brush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    internal static readonly Brush FallbackCard = Freeze(0x14, 0x1E, 0x2C);
    internal static readonly Brush FallbackBorder = Freeze(0x26, 0x33, 0x44);
    internal static readonly Brush FallbackText = Freeze(0xF1, 0xF5, 0xF9);
    internal static readonly Brush FallbackAccent = Freeze(0x5E, 0xEA, 0xD4);
    internal static readonly Brush FallbackSuccess = Freeze(0x34, 0xD3, 0x99);
    internal static readonly Brush FallbackError = Freeze(0xF8, 0x71, 0x71);
    internal static readonly Brush FallbackWarn = Freeze(0xFB, 0xBF, 0x24);

    internal static Border WrapStepCard(FrameworkElement host, string stepTitle, params UIElement[] children)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = stepTitle,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            Foreground = Res(host, "AccentPrimary", FallbackAccent),
            Margin = new Thickness(0, 0, 0, 8)
        });
        foreach (var child in children)
            sp.Children.Add(child);
        return new Border
        {
            Background = Res(host, "BgCard", FallbackCard),
            BorderBrush = Res(host, "BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Child = sp
        };
    }

    public CreateBackupRequest? Result { get; private set; }

    public CreateBackupDialog(
        Window? owner,
        IReadOnlyList<(string Id, string Label)> instances,
        string defaultDestination)
    {
        if (owner is not null) Owner = owner;
        Title = "Assistente — Criar backup";
        Width = 560;
        Height = 600;
        MaxHeight = 640;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res(this, "BgPrimary", FallbackBg);
        Foreground = Res(this, "TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        ResizeMode = ResizeMode.NoResize;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        destBox.Text = defaultDestination;

        modeCombo.Items.Add(new ComboBoxItem { Tag = BackupMode.Full, Content = "Backup completo dos dados do gestor" });
        modeCombo.Items.Add(new ComboBoxItem { Tag = BackupMode.SingleInstance, Content = "Backup individual de uma instância" });
        modeCombo.Items.Add(new ComboBoxItem { Tag = BackupMode.Custom, Content = "Backup personalizado (selecionar componentes)" });
        modeCombo.SelectedIndex = 0;

        foreach (var inst in instances)
            instanceCombo.Items.Add(new ComboBoxItem { Tag = inst.Id, Content = $"{inst.Label} ({inst.Id})" });
        if (instanceCombo.Items.Count > 0) instanceCombo.SelectedIndex = 0;
        instancePanel.Children.Add(new TextBlock { Text = "Instância alvo:" });
        instancePanel.Children.Add(instanceCombo);

        portabilityCombo.Items.Add(new ComboBoxItem { Tag = BackupPortabilityMode.LocalProtected, Content = "Local protegido (preserva DPAPI deste utilizador Windows)" });
        portabilityCombo.Items.Add(new ComboBoxItem { Tag = BackupPortabilityMode.PortableNoCredentials, Content = "Portátil sem credenciais (padrão seguro entre PCs)" });
        portabilityCombo.Items.Add(new ComboBoxItem { Tag = BackupPortabilityMode.PortableEncryptedCredentials, Content = "Portátil cifrado (AES-256-GCM com palavra-passe)" });
        portabilityCombo.SelectedIndex = 0;

        passPanel.Children.Add(new TextBlock { Text = "Palavra-passe portátil (mín. 8 caracteres):" });
        passPanel.Children.Add(passBox);

        var compsPanel = new StackPanel { Margin = new Thickness(0, 2, 0, 8) };
        compsPanel.Children.Add(chkSettings);
        compsPanel.Children.Add(chkInstances);
        compsPanel.Children.Add(chkCfgs);
        compsPanel.Children.Add(chkExtensions);
        compsPanel.Children.Add(chkMaps);
        compsPanel.Children.Add(chkAutomations);
        compsPanel.Children.Add(chkLogs);

        var browseBtn = new Button { Content = "Pasta…", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(6, 4, 0, 8) };
        browseBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Escolher pasta de backup", InitialDirectory = destBox.Text };
            if (dlg.ShowDialog(this) == true) destBox.Text = dlg.FolderName;
        };
        var destRow = new DockPanel();
        DockPanel.SetDock(browseBtn, Dock.Right);
        destRow.Children.Add(browseBtn);
        destRow.Children.Add(destBox);

        var okBtn = new Button { Content = "Criar backup", Padding = new Thickness(15, 7, 15, 7), Margin = new Thickness(8, 0, 0, 0) };
        if (TryFindResource("PrimaryButton") is Style primaryCreateStyle)
            okBtn.Style = primaryCreateStyle;
        var cancelBtn = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(14, 7, 14, 7) };
        okBtn.Click += CreateClick;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(okBtn);

        var form = new StackPanel();
        form.Children.Add(new TextBlock
        {
            Text = "Nota: os ficheiros oficiais do CS2 (~70 GiB recuperáveis pelo SteamCMD) são excluídos por padrão.",
            Foreground = Res(this, "AccentPrimary", FallbackAccent),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });
        form.Children.Add(WrapStepCard(this, "Passo 1 · Identificação e modalidade",
            new TextBlock { Text = "Nome do backup:" }, nameBox,
            new TextBlock { Text = "Descrição (opcional):" }, descBox,
            new TextBlock { Text = "Modalidade:" }, modeCombo,
            instancePanel));
        form.Children.Add(WrapStepCard(this, "Passo 2 · Seleção de componentes", compsPanel));
        form.Children.Add(WrapStepCard(this, "Passo 3 · Portabilidade, proteção e destino",
            new TextBlock { Text = "Segurança e portabilidade:" }, portabilityCombo,
            passPanel,
            new TextBlock { Text = "Diretório de destino:" }, destRow,
            protectedCheck));

        var root = new DockPanel { Margin = new Thickness(18) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        buttons.Margin = new Thickness(0, 12, 0, 0);
        root.Children.Add(buttons);
        root.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        modeCombo.SelectionChanged += (_, _) => UpdateState();
        portabilityCombo.SelectionChanged += (_, _) => UpdateState();
        UpdateState();
    }

    private BackupMode SelectedMode => (modeCombo.SelectedItem as ComboBoxItem)?.Tag is BackupMode m ? m : BackupMode.Full;
    private BackupPortabilityMode SelectedPortability => (portabilityCombo.SelectedItem as ComboBoxItem)?.Tag is BackupPortabilityMode p ? p : BackupPortabilityMode.LocalProtected;

    private void UpdateState()
    {
        var mode = SelectedMode;
        instancePanel.Visibility = mode == BackupMode.SingleInstance ? Visibility.Visible : Visibility.Collapsed;
        passPanel.Visibility = SelectedPortability == BackupPortabilityMode.PortableEncryptedCredentials ? Visibility.Visible : Visibility.Collapsed;

        bool custom = mode == BackupMode.Custom;
        chkSettings.IsEnabled = chkInstances.IsEnabled = chkCfgs.IsEnabled = chkExtensions.IsEnabled = chkMaps.IsEnabled = chkAutomations.IsEnabled = custom || mode == BackupMode.SingleInstance;
        if (mode == BackupMode.Full)
        {
            chkSettings.IsChecked = chkInstances.IsChecked = chkCfgs.IsChecked = chkExtensions.IsChecked = chkMaps.IsChecked = chkAutomations.IsChecked = true;
        }
        else if (mode == BackupMode.SingleInstance)
        {
            chkSettings.IsChecked = chkExtensions.IsChecked = false;
            chkInstances.IsChecked = chkCfgs.IsChecked = chkMaps.IsChecked = chkAutomations.IsChecked = true;
        }
    }

    private BackupComponents CollectComponents()
    {
        var c = BackupComponents.None;
        if (chkSettings.IsChecked == true) c |= BackupComponents.ManagerSettings;
        if (chkInstances.IsChecked == true) c |= BackupComponents.Instances;
        if (chkCfgs.IsChecked == true) c |= BackupComponents.ServerCfgs;
        if (chkExtensions.IsChecked == true) c |= BackupComponents.Extensions;
        if (chkMaps.IsChecked == true) c |= BackupComponents.MapsAndRotations;
        if (chkAutomations.IsChecked == true) c |= BackupComponents.Automations;
        if (chkLogs.IsChecked == true) c |= BackupComponents.LogsAndHistory;
        return c;
    }

    private void CreateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var mode = SelectedMode;
            var port = SelectedPortability;
            var comps = CollectComponents();
            if (comps == BackupComponents.None)
                throw new ArgumentException("Selecione pelo menos um componente para incluir no backup.");

            string? targetId = mode == BackupMode.SingleInstance ? (instanceCombo.SelectedItem as ComboBoxItem)?.Tag as string : null;
            if (mode == BackupMode.SingleInstance && string.IsNullOrWhiteSpace(targetId))
                throw new ArgumentException("Nenhuma instância disponível para backup individual.");

            if (port == BackupPortabilityMode.PortableEncryptedCredentials && passBox.Password.Length < BackupCrypto.MinPassphraseLength)
                throw new ArgumentException($"A palavra-passe portátil deve ter pelo menos {BackupCrypto.MinPassphraseLength} caracteres.");

            BackupService.ValidateStorageDirectory(destBox.Text);
            if (string.IsNullOrWhiteSpace(nameBox.Text))
                throw new ArgumentException("Indique um nome para o backup.");

            Result = new CreateBackupRequest(
                nameBox.Text.Trim(),
                descBox.Text.Trim(),
                mode,
                comps,
                port,
                targetId,
                destBox.Text.Trim(),
                port == BackupPortabilityMode.PortableEncryptedCredentials ? passBox.Password : null,
                protectedCheck.IsChecked == true);
            DialogResult = true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            MessageBox.Show(this, ex.Message, "Dados de backup inválidos", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

public sealed class RestoreBackupDialog : Window
{
    private readonly BackupService service;
    private readonly string backupPath;
    private readonly CheckBox chkSettings = new() { Content = "Configurações gerais do gestor", Foreground = Brushes.White };
    private readonly CheckBox chkInstances = new() { Content = "Perfis e instâncias", Foreground = Brushes.White };
    private readonly CheckBox chkCfgs = new() { Content = "Configurações CFG", Foreground = Brushes.White };
    private readonly CheckBox chkExtensions = new() { Content = "Frameworks e plugins", Foreground = Brushes.White };
    private readonly CheckBox chkMaps = new() { Content = "Mapas e rotações", Foreground = Brushes.White };
    private readonly CheckBox chkAutomations = new() { Content = "Automatizações (importadas desativadas)", Foreground = Brushes.White };
    private readonly CheckBox chkLogs = new() { Content = "Logs e históricos", Foreground = Brushes.White };

    private readonly CheckBox importAsNewCheck = new() { Content = "Importar como nova instância", Foreground = Brushes.White, Margin = new Thickness(0, 6, 0, 4) };
    private readonly StackPanel newInstancePanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox newIdBox = new() { Text = "imported-" + Guid.NewGuid().ToString("N")[..6], Margin = new Thickness(0, 2, 0, 6) };
    private readonly TextBox newPortBox = new() { Text = "27055", Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 6) };
    private readonly PasswordBox passBox = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly StackPanel passPanel = new() { Visibility = Visibility.Collapsed };
    private readonly CheckBox preRestorePointCheck = new() { Content = "Criar ponto de recuperação antes de aplicar alterações", IsChecked = true, Foreground = Brushes.White, Margin = new Thickness(0, 6, 0, 4) };
    private readonly CheckBox confirmCheck = new() { Content = "Confirmo o restauro destrutivo nos componentes selecionados (servidores não arrancam automaticamente).", Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 8) };

    private readonly TextBlock previewSummary = new() { Text = "A verificar arquivo e pré-visualizar alterações…", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gold };
    private readonly ListBox filesList = new() { Height = 120, Margin = new Thickness(0, 4, 0, 8) };
    private readonly ListBox conflictsList = new() { Height = 90, Margin = new Thickness(0, 4, 0, 8) };
    private readonly Button restoreBtn = new() { Content = "Restaurar agora", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };

    public RestoreOptions? Result { get; private set; }

    public RestoreBackupDialog(Window? owner, BackupService service, string backupPath)
    {
        this.service = service;
        this.backupPath = backupPath;

        if (owner is not null) Owner = owner;
        Title = "Assistente — Verificar e restaurar backup";
        Width = 620;
        MaxHeight = 620;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = TryFindResource("BgPrimary") as Brush ?? CreateBackupDialog.FallbackBg;
        Foreground = TryFindResource("TextPrimary") as Brush ?? CreateBackupDialog.FallbackText;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        ResizeMode = ResizeMode.NoResize;
        ModalWindowHelper.ApplyStandardModalBehavior(this);
        if (TryFindResource("PrimaryButton") is Style primaryRestoreStyle)
            restoreBtn.Style = primaryRestoreStyle;

        newInstancePanel.Children.Add(new TextBlock { Text = "Novo ID da instância:" });
        newInstancePanel.Children.Add(newIdBox);
        newInstancePanel.Children.Add(new TextBlock { Text = "Nova porta UDP/TCP:" });
        newInstancePanel.Children.Add(newPortBox);

        passPanel.Children.Add(new TextBlock { Text = "Palavra-passe das credenciais portáteis:" });
        passPanel.Children.Add(passBox);

        var compsPanel = new StackPanel { Margin = new Thickness(0, 2, 0, 8) };
        compsPanel.Children.Add(chkSettings);
        compsPanel.Children.Add(chkInstances);
        compsPanel.Children.Add(chkCfgs);
        compsPanel.Children.Add(chkExtensions);
        compsPanel.Children.Add(chkMaps);
        compsPanel.Children.Add(chkAutomations);
        compsPanel.Children.Add(chkLogs);

        var cancelBtn = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(14, 7, 14, 7) };
        restoreBtn.Click += RestoreClick;
        var previewBtn = new Button { Content = "Atualizar pré-visualização", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 0) };
        previewBtn.Click += async (_, _) => await LoadPreviewAsync();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(previewBtn);
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(restoreBtn);

        previewSummary.Foreground = CreateBackupDialog.FallbackWarn;
        var form = new StackPanel { Margin = new Thickness(18) };
        form.Children.Add(CreateBackupDialog.WrapStepCard(this, "Passo 1 · Verificação SHA-256 e pré-visualização",
            previewSummary,
            new TextBlock { Text = "Ficheiros incluídos no backup:", Margin = new Thickness(0, 6, 0, 0) },
            filesList,
            new TextBlock { Text = "Conflitos, bloqueios e avisos de credenciais:" },
            conflictsList));
        form.Children.Add(CreateBackupDialog.WrapStepCard(this, "Passo 2 · Seleção de componentes", compsPanel));
        form.Children.Add(CreateBackupDialog.WrapStepCard(this, "Passo 3 · Destino, segurança e confirmação",
            importAsNewCheck, newInstancePanel, passPanel, preRestorePointCheck, confirmCheck));
        form.Children.Add(buttons);

        Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        importAsNewCheck.Checked += async (_, _) => { newInstancePanel.Visibility = Visibility.Visible; await LoadPreviewAsync(); };
        importAsNewCheck.Unchecked += async (_, _) => { newInstancePanel.Visibility = Visibility.Collapsed; await LoadPreviewAsync(); };
        Loaded += async (_, _) => await InitializeFromManifestAsync();
    }

    private async Task InitializeFromManifestAsync()
    {
        var verify = await service.VerifyBackupAsync(backupPath);
        if (verify.Manifest is not null)
        {
            var c = verify.Manifest.Components;
            chkSettings.IsChecked = chkSettings.IsEnabled = c.HasFlag(BackupComponents.ManagerSettings);
            chkInstances.IsChecked = chkInstances.IsEnabled = c.HasFlag(BackupComponents.Instances);
            chkCfgs.IsChecked = chkCfgs.IsEnabled = c.HasFlag(BackupComponents.ServerCfgs);
            chkExtensions.IsChecked = chkExtensions.IsEnabled = c.HasFlag(BackupComponents.Extensions);
            chkMaps.IsChecked = chkMaps.IsEnabled = c.HasFlag(BackupComponents.MapsAndRotations);
            chkAutomations.IsChecked = chkAutomations.IsEnabled = c.HasFlag(BackupComponents.Automations);
            chkLogs.IsChecked = chkLogs.IsEnabled = c.HasFlag(BackupComponents.LogsAndHistory);
            passPanel.Visibility = verify.Manifest.Portability == BackupPortabilityMode.PortableEncryptedCredentials
                ? Visibility.Visible : Visibility.Collapsed;
        }
        await LoadPreviewAsync();
    }

    private BackupComponents SelectedComponents()
    {
        var c = BackupComponents.None;
        if (chkSettings.IsChecked == true) c |= BackupComponents.ManagerSettings;
        if (chkInstances.IsChecked == true) c |= BackupComponents.Instances;
        if (chkCfgs.IsChecked == true) c |= BackupComponents.ServerCfgs;
        if (chkExtensions.IsChecked == true) c |= BackupComponents.Extensions;
        if (chkMaps.IsChecked == true) c |= BackupComponents.MapsAndRotations;
        if (chkAutomations.IsChecked == true) c |= BackupComponents.Automations;
        if (chkLogs.IsChecked == true) c |= BackupComponents.LogsAndHistory;
        return c;
    }

    private async Task LoadPreviewAsync()
    {
        int? newPort = int.TryParse(newPortBox.Text.Trim(), out int p) ? p : null;
        var opts = new RestoreOptions(
            SelectedComponents(),
            null,
            importAsNewCheck.IsChecked == true,
            newIdBox.Text.Trim(),
            newPort,
            passBox.Password,
            preRestorePointCheck.IsChecked == true);

        var preview = await service.PreviewRestoreAsync(backupPath, opts);
        previewSummary.Text = preview.Verification.State == BackupIntegrityState.Verified
            ? $"Verificado · {preview.FilesToRestore.Count} ficheiro(s) selecionados · Instâncias afetadas: {(preview.AffectedInstanceIds.Count == 0 ? "Nenhuma" : string.Join(", ", preview.AffectedInstanceIds))}"
            : $"BLOQUEADO ({preview.Verification.State}): {preview.Verification.Summary}";
        previewSummary.Foreground = preview.CanProceed
            ? (TryFindResource("StatusSuccess") as Brush ?? CreateBackupDialog.FallbackSuccess)
            : (TryFindResource("StatusError") as Brush ?? CreateBackupDialog.FallbackError);

        filesList.ItemsSource = preview.FilesToRestore.Select(f => $"[{f.Component}] {f.ArchivePath} ({f.SizeBytes} B)").ToArray();

        var alerts = new List<string>();
        foreach (string active in preview.ActiveBlockingInstances)
            alerts.Add($"[BLOQUEIO ATIVO] Pare a instância {active} antes de restaurar.");
        foreach (var conf in preview.Conflicts)
            alerts.Add($"[{conf.Kind}] {conf.Detail}");
        foreach (var cred in preview.CredentialsRequiringReconfiguration)
            alerts.Add($"[CREDENCIAL] Reconfigurar após restauro: {cred}");
        if (alerts.Count == 0) alerts.Add("Sem conflitos nem bloqueios detetados.");
        conflictsList.ItemsSource = alerts;

        restoreBtn.IsEnabled = preview.CanProceed;
    }

    private void RestoreClick(object sender, RoutedEventArgs e)
    {
        if (confirmCheck.IsChecked != true)
        {
            MessageBox.Show(this, "Marque a confirmação explícita antes de continuar.", "Confirmação obrigatória", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        int? newPort = null;
        if (importAsNewCheck.IsChecked == true)
        {
            if (!int.TryParse(newPortBox.Text.Trim(), out int p) || p < 1024 || p > 65535)
            {
                MessageBox.Show(this, "Indique uma porta válida entre 1024 e 65535.", "Porta inválida", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            newPort = p;
        }

        Result = new RestoreOptions(
            SelectedComponents(),
            null,
            importAsNewCheck.IsChecked == true,
            newIdBox.Text.Trim(),
            newPort,
            passBox.Visibility == Visibility.Visible ? passBox.Password : null,
            preRestorePointCheck.IsChecked == true);
        DialogResult = true;
    }
}
