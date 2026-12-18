using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using Microsoft.Win32;

namespace CS2Servers.Desktop.Views;

public partial class BackupsView : UserControl, IModuleView
{
    private const string ScheduledBackupTaskId = "scheduled-backup-v2";
    private static readonly SolidColorBrush VerifiedBrush = FreezeBrush(0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush ErrorBrush = FreezeBrush(0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush UnverifiedBrush = FreezeBrush(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush ProtectedBrush = FreezeBrush(0x5E, 0xEA, 0xD4);
    private static readonly SolidColorBrush NeutralBrush = FreezeBrush(0x94, 0xA3, 0xB8);

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    internal sealed class BackupCardItem(BackupCatalogEntry entry)
    {
        public BackupCatalogEntry Entry { get; } = entry;
        public string IntegrityLabel => Entry.IntegrityState switch
        {
            BackupIntegrityState.Verified => "Verificado (SHA-256)",
            BackupIntegrityState.Corrupted => "Corrompido",
            BackupIntegrityState.IncompatibleVersion => "Versão incompatível",
            _ => "Não verificado"
        };
        public Brush IntegrityBrush => Entry.IntegrityState switch
        {
            BackupIntegrityState.Verified => VerifiedBrush,
            BackupIntegrityState.Corrupted or BackupIntegrityState.IncompatibleVersion => ErrorBrush,
            _ => UnverifiedBrush
        };
        public string ProtectionLabel => Entry.IsProtected
            ? "Protegido"
            : (Entry.IsRecoveryPoint ? $"Ponto ({Entry.RecoveryTrigger})" : "Padrão");
        public Brush ProtectionBrush => Entry.IsProtected ? ProtectedBrush : NeutralBrush;
        public string DetailsLine =>
            $"{Entry.CreatedAtUtc.LocalDateTime:g} · {Entry.Mode} · {Entry.Portability} · {Entry.ArchiveSizeBytes / 1024.0:0.0} KiB · Instâncias: {(Entry.InstanceIds.Count == 0 ? "Base/Geral" : string.Join(", ", Entry.InstanceIds))}";
        public string PathLine => Entry.FilePath;
        public string ProtectLabel => Entry.IsProtected ? "Desproteger" : "Proteger";
    }

    private readonly BackupService backupService;
    private readonly AutomationSchedulerService? scheduler;
    private readonly Func<IReadOnlyList<(string Id, string Label)>> resolveInstances;
    private readonly Func<bool> isProfileModeActive;
    private readonly Func<Task> onProfileRestored;
    private readonly Action onBackupsChanged;
    private readonly WorkerBridgeService? workerBridge;
    private readonly Func<bool>? isWorkerModeActive;

    private bool ShouldDelegateToWorker => workerBridge is not null && isWorkerModeActive?.Invoke() == true && isProfileModeActive();

    private IReadOnlyList<BackupCatalogEntry> allBackups = [];
    private IReadOnlyList<BackupHistoryEntry> allHistory = [];
    private CancellationTokenSource? activeCts;
    private bool disposed;

    public BackupsView(
        BackupService backupService,
        AutomationSchedulerService? scheduler,
        Func<IReadOnlyList<(string Id, string Label)>> resolveInstances,
        Func<bool> isProfileModeActive,
        Func<Task> onProfileRestored,
        Action onBackupsChanged,
        WorkerBridgeService? workerBridge = null,
        Func<bool>? isWorkerModeActive = null)
    {
        InitializeComponent();
        this.backupService = backupService;
        this.scheduler = scheduler;
        this.resolveInstances = resolveInstances;
        this.isProfileModeActive = isProfileModeActive;
        this.onProfileRestored = onProfileRestored;
        this.onBackupsChanged = onBackupsChanged;
        this.workerBridge = workerBridge;
        this.isWorkerModeActive = isWorkerModeActive;
    }

    public bool HasActiveOperation => activeCts is not null;
    public string ActiveOperationDescription => "Operação de backup / verificação em curso";
    public event Action? ActiveOperationCompleted;

    public void SaveUiState(ModuleUiStateCache cache)
    {
        cache.Save(NavSection.Backups, new ModuleUiState(
            SelectedTabIndex: BackupsTabs.SelectedIndex,
            SearchQuery: BackupSearchBox.Text,
            FilterIndex: BackupFilterBox.SelectedIndex,
            SecondarySearchQuery: BackupHistorySearchBox.Text,
            SecondaryFilterIndex: BackupHistoryFilterBox.SelectedIndex));
    }

    public void RestoreUiState(ModuleUiStateCache cache)
    {
        var st = cache.TryGet(NavSection.Backups);
        if (st is null) return;
        BackupsTabs.SelectedIndex = Math.Clamp(st.SelectedTabIndex, 0, Math.Max(0, BackupsTabs.Items.Count - 1));
        BackupSearchBox.Text = st.SearchQuery;
        if (st.FilterIndex >= 0 && st.FilterIndex < BackupFilterBox.Items.Count)
            BackupFilterBox.SelectedIndex = st.FilterIndex;
        BackupHistorySearchBox.Text = st.SecondarySearchQuery;
        if (st.SecondaryFilterIndex >= 0 && st.SecondaryFilterIndex < BackupHistoryFilterBox.Items.Count)
            BackupHistoryFilterBox.SelectedIndex = st.SecondaryFilterIndex;
    }

    public void OnNavigatedTo()
    {
        if (disposed) return;
        _ = RefreshAllAsync();
    }

    public void OnNavigatedFrom()
    {
        // Preserva backups, verificações e restauros em execução ao mudar de página.
    }

    public void ApplyResponsiveLayout(double centralWidth, double centralHeight)
    {
        BackupsKpiGrid.Columns = centralWidth < 460 ? 1 : (centralWidth < 740 ? 2 : 4);
        BackupsRootGrid.Height = Math.Max(580, centralHeight);
    }

    public void CancelActiveOperation() => activeCts?.Cancel();

    private Window? OwnerWindow => Window.GetWindow(this);

    public async Task RefreshAllAsync()
    {
        if (disposed) return;
        var settings = await backupService.GetSettingsAsync();
        allBackups = await backupService.ListBackupsAsync();
        allHistory = await backupService.ListHistoryAsync();
        if (disposed) return;

        long totalBytes = allBackups.Sum(b => b.ArchiveSizeBytes);
        UsedSpaceKpiCard.Value = totalBytes >= 1024 * 1024
            ? $"{totalBytes / (1024.0 * 1024.0):0.0} MiB"
            : $"{totalBytes / 1024.0:0.0} KiB";

        int verifiedCount = allBackups.Count(b => b.IntegrityState == BackupIntegrityState.Verified);
        int protectedCount = allBackups.Count(b => b.IsProtected);
        int recoveryCount = allBackups.Count(b => b.IsRecoveryPoint);

        TotalBackupsKpiCard.Value = allBackups.Count.ToString();
        TotalBackupsKpiCard.Subtitle = $"Verificados: {verifiedCount}";
        ProtectedBackupsKpiCard.Value = protectedCount.ToString();
        ProtectedBackupsKpiCard.Subtitle = $"Pontos automáticos: {recoveryCount}";

        var latestOk = allBackups.Where(b => b.IntegrityState == BackupIntegrityState.Verified)
            .OrderByDescending(b => b.CreatedAtUtc)
            .FirstOrDefault();
        LastVerifiedKpiCard.Value = latestOk is null ? "Nenhum" : latestOk.CreatedAtUtc.LocalDateTime.ToString("dd/MM HH:mm");
        LastVerifiedKpiCard.Subtitle = latestOk is null ? "Sem verificação SHA-256" : latestOk.Name;

        StoragePathCard.Text = $"Pasta: {settings.StorageDirectory}";
        StoragePathCard.ToolTip = settings.StorageDirectory;

        SchedDestBox.Text = settings.StorageDirectory;
        MaxCountBox.Text = settings.Retention.MaxCount?.ToString() ?? "";
        MaxAgeDaysBox.Text = settings.Retention.MaxAgeDays?.ToString() ?? "";
        MaxSizeMbBox.Text = settings.Retention.MaxTotalBytes is long mb ? (mb / (1024 * 1024)).ToString() : "";
        MaxExtractedMbBox.Text = (BackupService.ResolveEffectiveMaxExtractedBytes(settings) / (1024L * 1024L)).ToString();
        AutoRecoveryPointsCheck.IsChecked = settings.AutoRecoveryPointsEnabled;

        var c = settings.DefaultScheduledComponents;
        SchedCompSettings.IsChecked = c.HasFlag(BackupComponents.ManagerSettings);
        SchedCompInstances.IsChecked = c.HasFlag(BackupComponents.Instances);
        SchedCompCfgs.IsChecked = c.HasFlag(BackupComponents.ServerCfgs);
        SchedCompExtensions.IsChecked = c.HasFlag(BackupComponents.Extensions);
        SchedCompMaps.IsChecked = c.HasFlag(BackupComponents.MapsAndRotations);
        SchedCompAutos.IsChecked = c.HasFlag(BackupComponents.Automations);
        SchedCompLogs.IsChecked = c.HasFlag(BackupComponents.LogsAndHistory);

        var schedTask = scheduler?.GetTasksSnapshot().FirstOrDefault(t => t.Id == ScheduledBackupTaskId);
        if (schedTask is not null)
        {
            SchedEnabledCheck.IsChecked = schedTask.IsEnabled;
            SchedTimeBox.Text = (schedTask.TimeOfDay ?? new TimeOnly(4, 0)).ToString("HH:mm");
            SchedFreqCombo.SelectedIndex = schedTask.DaysOfWeek.Count == 0 ? 0 : schedTask.DaysOfWeek.Count == 1 ? 1 : 2;
            var days = new HashSet<DayOfWeek>(schedTask.DaysOfWeek);
            foreach (CheckBox chk in SchedDaysPanel.Children.OfType<CheckBox>())
                chk.IsChecked = int.TryParse(chk.Tag?.ToString(), out int d) && days.Contains((DayOfWeek)d);
            SchedTimesText.Text = $"Última: {(schedTask.LastRunUtc?.LocalDateTime.ToString("g") ?? "Nunca")} · Próxima: {(schedTask.NextRunUtc?.LocalDateTime.ToString("g") ?? "—")}";
        }
        else
        {
            SchedEnabledCheck.IsChecked = false;
            SchedTimesText.Text = "Agendamento ainda não configurado.";
        }

        ApplyBackupFilter();
        ApplyHistoryFilter();
    }

    private void ApplyBackupFilter()
    {
        if (BackupSearchBox is null || BackupFilterBox is null || BackupsList is null) return;
        string q = BackupSearchBox.Text.Trim();
        int f = BackupFilterBox.SelectedIndex;

        var filtered = allBackups.Where(b =>
        {
            bool matchFilter = f switch
            {
                1 => b.IntegrityState == BackupIntegrityState.Verified,
                2 => b.IsProtected,
                3 => b.IsRecoveryPoint,
                4 => b.Portability != BackupPortabilityMode.LocalProtected,
                _ => true
            };
            bool matchQ = q.Length == 0
                || b.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.FilePath.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.InstanceIds.Any(id => id.Contains(q, StringComparison.OrdinalIgnoreCase));
            return matchFilter && matchQ;
        }).Select(b => new BackupCardItem(b)).ToArray();

        BackupsList.ItemsSource = filtered;
        BackupsCountText.Text = $"{filtered.Length} de {allBackups.Count} backup(s)";
    }

    private void ApplyHistoryFilter()
    {
        if (BackupHistorySearchBox is null || BackupHistoryFilterBox is null || BackupHistoryList is null) return;
        string q = BackupHistorySearchBox.Text.Trim();
        int f = BackupHistoryFilterBox.SelectedIndex;

        var filtered = allHistory.AsEnumerable().Reverse().Where(h =>
        {
            bool matchF = f switch
            {
                1 => h.Status == "Concluída",
                2 => h.Status is "Falha" or "Revertida",
                3 => h.Status == "Cancelada",
                _ => true
            };
            bool matchQ = q.Length == 0
                || h.Operation.Contains(q, StringComparison.OrdinalIgnoreCase)
                || h.BackupName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || h.Message.Contains(q, StringComparison.OrdinalIgnoreCase);
            return matchF && matchQ;
        }).Select(h => $"[{h.FinishedUtc.LocalDateTime:g}] [{h.Status}] {h.Operation} · {h.BackupName} ({h.Duration.TotalSeconds:0.0}s, {h.SizeBytes / 1024.0:0.0} KiB) — {h.Message}").ToArray();

        BackupHistoryList.ItemsSource = filtered;
    }

    private void BackupFilterChanged(object sender, EventArgs e)
    {
        if (IsLoaded) ApplyBackupFilter();
    }

    private void HistoryFilterChanged(object sender, EventArgs e)
    {
        if (IsLoaded) ApplyHistoryFilter();
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private async Task RunOpAsync(Func<IProgress<string>, CancellationToken, Task> work)
    {
        if (activeCts is not null)
        {
            MessageBox.Show(OwnerWindow, "Já existe uma operação de backup em curso.", "Operação em curso", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        activeCts = new CancellationTokenSource();
        CreateBackupBtn.IsEnabled = ImportBackupFileBtn.IsEnabled = ChangeBackupDirBtn.IsEnabled = false;
        CancelBackupOpBtn.IsEnabled = true;
        BackupProgressBar.IsIndeterminate = true;
        var progress = new Progress<string>(msg =>
        {
            if (!disposed) Dispatcher.InvokeAsync(() => BackupsStatusBanner.Text = msg);
        });

        try
        {
            await work(progress, activeCts.Token);
            onBackupsChanged();
            await RefreshAllAsync();
        }
        catch (OperationCanceledException)
        {
            if (!disposed) BackupsStatusBanner.Text = "Operação cancelada com segurança.";
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            if (!disposed)
            {
                BackupsStatusBanner.Text = ex.Message;
                await RefreshAllAsync();
                MessageBox.Show(OwnerWindow, ex.Message, "Backups", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            activeCts?.Dispose();
            activeCts = null;
            if (!disposed)
            {
                BackupProgressBar.IsIndeterminate = false;
                BackupProgressBar.Value = 0;
                CreateBackupBtn.IsEnabled = ImportBackupFileBtn.IsEnabled = ChangeBackupDirBtn.IsEnabled = true;
                CancelBackupOpBtn.IsEnabled = false;
            }
            ActiveOperationCompleted?.Invoke();
        }
    }

    private void CancelOpClick(object sender, RoutedEventArgs e) => activeCts?.Cancel();

    private async void CreateBackupClick(object sender, RoutedEventArgs e)
    {
        var settings = await backupService.GetSettingsAsync();
        var dlg = new CreateBackupDialog(OwnerWindow, resolveInstances(), settings.StorageDirectory);
        if (dlg.ShowDialog() != true || dlg.Result is null) return;

        await RunOpAsync(async (progress, token) =>
        {
            if (ShouldDelegateToWorker)
            {
                progress.Report($"A criar backup '{dlg.Result.Name}' via Worker autónomo…");
                var resp = await workerBridge!.CreateBackupNowAsync(dlg.Result, token);
                if (!resp.Succeeded)
                    throw new IOException(resp.Summary);
                if (!disposed)
                    BackupsStatusBanner.Text = resp.Summary;
            }
            else
            {
                var created = await Task.Run(() => backupService.CreateBackupAsync(dlg.Result, progress, token), token);
                if (!disposed)
                    BackupsStatusBanner.Text = $"Backup '{created.Name}' criado e verificado ({created.ArchiveSizeBytes / 1024.0:0.0} KiB).";
            }
        });
    }

    private async void ImportExternalBackupClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Selecionar arquivo ZIP de backup CS2 V2",
            Filter = "Arquivos de backup (*.zip)|*.zip",
            AddToRecent = false
        };
        if (dlg.ShowDialog(OwnerWindow) != true) return;
        await ExecuteRestoreWizardAsync(dlg.FileName);
    }

    private async void ChangeStorageDirClick(object sender, RoutedEventArgs e)
    {
        var settings = await backupService.GetSettingsAsync();
        var dlg = new OpenFolderDialog { Title = "Diretório de armazenamento dos backups", InitialDirectory = settings.StorageDirectory };
        if (dlg.ShowDialog(OwnerWindow) != true) return;

        try
        {
            await backupService.SaveSettingsAsync(settings with { StorageDirectory = dlg.FolderName });
            BackupsStatusBanner.Text = $"Diretório de backups atualizado para: {dlg.FolderName}";
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Diretório inválido", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void VerifyItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackupCatalogEntry entry }) return;
        await RunOpAsync(async (progress, token) =>
        {
            progress.Report($"A verificar SHA-256 de '{entry.Name}'…");
            if (ShouldDelegateToWorker)
            {
                var resp = await workerBridge!.VerifyBackupAsync(entry.FilePath, token);
                if (!disposed)
                    BackupsStatusBanner.Text = $"{entry.Name}: {resp.Summary}";
                if (!resp.Succeeded)
                    MessageBox.Show(OwnerWindow, resp.Summary, "Falha de integridade", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                var res = await Task.Run(() => backupService.VerifyBackupAsync(entry.FilePath, token), token);
                if (!disposed)
                    BackupsStatusBanner.Text = $"{entry.Name}: {res.State} — {res.Summary}";
                if (res.State != BackupIntegrityState.Verified)
                    MessageBox.Show(OwnerWindow, res.Summary, "Falha de integridade", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        });
    }

    private async void RestoreItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackupCatalogEntry entry }) return;
        await ExecuteRestoreWizardAsync(entry.FilePath);
    }

    private async Task ExecuteRestoreWizardAsync(string backupPath)
    {
        if (!isProfileModeActive())
        {
            MessageBox.Show(OwnerWindow, "O restauro requer o Perfil V2 ativo (bloqueado no modo de demonstração).", "Modo de demonstração", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new RestoreBackupDialog(OwnerWindow, backupService, backupPath);
        if (dlg.ShowDialog() != true || dlg.Result is null) return;

        await RunOpAsync(async (progress, token) =>
        {
            var res = await Task.Run(() => backupService.RestoreBackupAsync(backupPath, dlg.Result, progress, token), token);
            await onProfileRestored();
            string credNote = res.CredentialsRequiringReconfiguration.Count == 0
                ? ""
                : "\n\nCredenciais a reconfigurar:\n• " + string.Join("\n• ", res.CredentialsRequiringReconfiguration);
            if (!disposed) BackupsStatusBanner.Text = res.Message;
            MessageBox.Show(OwnerWindow, res.Message + credNote, "Restauro concluído", MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    private async void ExportItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackupCatalogEntry entry }) return;

        string? passphrase = PromptPortablePassphrase();
        if (passphrase is null && MessageBox.Show(OwnerWindow, "Exportar no modo portátil sem credenciais (recomendado)?\n\nClique 'Não' para cancelar.", "Exportação portátil", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var mode = string.IsNullOrEmpty(passphrase)
            ? BackupPortabilityMode.PortableNoCredentials
            : BackupPortabilityMode.PortableEncryptedCredentials;

        var save = new SaveFileDialog
        {
            Title = "Exportar backup portátil",
            Filter = "Arquivo ZIP (*.zip)|*.zip",
            FileName = Path.GetFileNameWithoutExtension(entry.FilePath) + "-portable.zip",
            AddToRecent = false
        };
        if (save.ShowDialog(OwnerWindow) != true) return;

        await RunOpAsync(async (progress, token) =>
        {
            var exported = await Task.Run(() => backupService.ExportBackupAsync(entry.FilePath, save.FileName, mode, passphrase, progress, token), token);
            if (!disposed) BackupsStatusBanner.Text = $"Exportado '{exported.FilePath}' ({mode}).";
        });
    }

    private string? PromptPortablePassphrase()
    {
        var pwBox = new PasswordBox { Margin = new Thickness(0, 8, 0, 12) };
        var ok = new Button { Content = "Cifrar c/ palavra-passe", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0) };
        if (TryFindResource("PrimaryButton") is Style primary)
            ok.Style = primary;
        var skip = new Button { Content = "Exportar sem credenciais", IsCancel = true, Padding = new Thickness(12, 6, 12, 6) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(skip);
        row.Children.Add(ok);
        var stack = new StackPanel { Margin = new Thickness(18) };
        stack.Children.Add(new TextBlock
        {
            Text = "Opcional: indique uma palavra-passe (mín. 8 caracteres) para exportar credenciais cifradas com AES-256-GCM:",
            TextWrapping = TextWrapping.Wrap,
            Foreground = TryFindResource("TextPrimary") as Brush ?? Brushes.White
        });
        stack.Children.Add(pwBox);
        stack.Children.Add(row);

        var dialog = new Window
        {
            Title = "Opções de exportação portátil",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = OwnerWindow,
            Content = stack,
            Background = TryFindResource("BgPrimary") as Brush ?? FreezeBrush(0x0B, 0x10, 0x18),
            Foreground = TryFindResource("TextPrimary") as Brush ?? Brushes.White,
            ResizeMode = ResizeMode.NoResize
        };
        ok.Click += (_, _) =>
        {
            if (pwBox.Password.Length < BackupCrypto.MinPassphraseLength)
                MessageBox.Show(dialog, $"Mínimo de {BackupCrypto.MinPassphraseLength} caracteres.", "Palavra-passe curta", MessageBoxButton.OK, MessageBoxImage.Warning);
            else
                dialog.DialogResult = true;
        };
        return dialog.ShowDialog() == true ? pwBox.Password : null;
    }

    private async void ToggleProtectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackupCatalogEntry entry }) return;
        await backupService.SetProtectedAsync(entry.Id, !entry.IsProtected);
        await RefreshAllAsync();
    }

    private async void DeleteItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackupCatalogEntry entry }) return;
        if (entry.IsProtected)
        {
            MessageBox.Show(OwnerWindow, "Desproteja primeiro este backup antes de o remover.", "Backup protegido", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show(OwnerWindow, $"Remover definitivamente '{entry.Name}' do disco?", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        if (ShouldDelegateToWorker)
            await workerBridge!.DeleteBackupAsync(entry.Id);
        else
            await backupService.DeleteBackupAsync(entry.Id);
        onBackupsChanged();
        await RefreshAllAsync();
    }

    private async void SaveScheduleClick(object sender, RoutedEventArgs e)
    {
        try
        {
            BackupService.ValidateStorageDirectory(SchedDestBox.Text);
            if (!TimeOnly.TryParseExact(SchedTimeBox.Text.Trim(), "HH:mm", out var timeOfDay))
                throw new ArgumentException("Hora inválida. Use HH:mm (ex. 04:00).");

            int? maxCount = string.IsNullOrWhiteSpace(MaxCountBox.Text) ? null : int.Parse(MaxCountBox.Text.Trim());
            int? maxAge = string.IsNullOrWhiteSpace(MaxAgeDaysBox.Text) ? null : int.Parse(MaxAgeDaysBox.Text.Trim());
            long? maxBytes = string.IsNullOrWhiteSpace(MaxSizeMbBox.Text) ? null : long.Parse(MaxSizeMbBox.Text.Trim()) * 1024L * 1024L;
            long maxExtractedMb = string.IsNullOrWhiteSpace(MaxExtractedMbBox.Text)
                ? BackupService.DefaultMaxBackupExtractedBytes / (1024L * 1024L)
                : long.Parse(MaxExtractedMbBox.Text.Trim());
            if (maxExtractedMb < BackupService.MinBackupExtractedBytes / (1024L * 1024L)
                || maxExtractedMb > BackupService.AbsoluteMaxBackupExtractedBytes / (1024L * 1024L))
            {
                throw new ArgumentException("O limite de extração deve estar entre 64 e 4096 MiB.");
            }

            var comps = BackupComponents.None;
            if (SchedCompSettings.IsChecked == true) comps |= BackupComponents.ManagerSettings;
            if (SchedCompInstances.IsChecked == true) comps |= BackupComponents.Instances;
            if (SchedCompCfgs.IsChecked == true) comps |= BackupComponents.ServerCfgs;
            if (SchedCompExtensions.IsChecked == true) comps |= BackupComponents.Extensions;
            if (SchedCompMaps.IsChecked == true) comps |= BackupComponents.MapsAndRotations;
            if (SchedCompAutos.IsChecked == true) comps |= BackupComponents.Automations;
            if (SchedCompLogs.IsChecked == true) comps |= BackupComponents.LogsAndHistory;
            if (comps == BackupComponents.None)
                throw new ArgumentException("Selecione pelo menos um componente para o backup agendado.");

            var nextSettings = new BackupSettings(
                SchedDestBox.Text.Trim(),
                comps,
                new BackupRetentionPolicy(maxCount, maxAge, maxBytes),
                AutoRecoveryPointsCheck.IsChecked == true,
                maxExtractedMb * 1024L * 1024L);

            await backupService.SaveSettingsAsync(nextSettings);

            if (scheduler is not null)
            {
                var days = SchedFreqCombo.SelectedIndex == 0
                    ? Array.Empty<DayOfWeek>()
                    : SchedDaysPanel.Children.OfType<CheckBox>()
                        .Where(c => c.IsChecked == true && int.TryParse(c.Tag?.ToString(), out _))
                        .Select(c => (DayOfWeek)int.Parse(c.Tag!.ToString()!))
                        .ToArray();

                var backupTask = new AutomationTaskDefinition(
                    ScheduledBackupTaskId,
                    "Backup automático V2",
                    AutomationKind.CreateBackup,
                    SchedEnabledCheck.IsChecked == true,
                    ScheduleMode.DailyTime,
                    timeOfDay,
                    days,
                    1440,
                    AutomationTargetScope.SharedBase,
                    [],
                    MissedTaskPolicy.RunOnceOnStartup,
                    false,
                    0,
                    true,
                    null,
                    null,
                    null,
                    null,
                    null);

                if (ShouldDelegateToWorker)
                    await workerBridge!.UpsertAutomationTaskAsync(backupTask);
                else
                    await scheduler.UpsertTaskAsync(backupTask);
            }

            BackupsStatusBanner.Text = "Configuração de retenção e agendamento guardada.";
            onBackupsChanged();
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or IOException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Configuração inválida", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        activeCts?.Cancel();
        activeCts?.Dispose();
        activeCts = null;
        BackupsList.ItemsSource = null;
        BackupHistoryList.ItemsSource = null;
        allBackups = [];
        allHistory = [];
        ActiveOperationCompleted = null;
    }
}
