using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using Microsoft.Win32;

namespace CS2Servers.Desktop;

public partial class BackupsWindow : Window
{
    private const string ScheduledBackupTaskId = "scheduled-backup-v2";

    private sealed class BackupCardItem(BackupCatalogEntry entry)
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
            BackupIntegrityState.Verified => new SolidColorBrush(Color.FromRgb(100, 229, 178)),
            BackupIntegrityState.Corrupted or BackupIntegrityState.IncompatibleVersion => new SolidColorBrush(Color.FromRgb(247, 156, 156)),
            _ => new SolidColorBrush(Color.FromRgb(255, 204, 118))
        };
        public string ProtectedTag => Entry.IsProtected
            ? "[PROTEGIDO]"
            : Entry.IsRecoveryPoint ? $"[PONTO: {Entry.RecoveryTrigger}]" : "";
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

    private IReadOnlyList<BackupCatalogEntry> allBackups = [];
    private IReadOnlyList<BackupHistoryEntry> allHistory = [];
    private CancellationTokenSource? activeCts;

    public BackupsWindow(
        BackupService backupService,
        AutomationSchedulerService? scheduler,
        Func<IReadOnlyList<(string Id, string Label)>> resolveInstances,
        Func<bool> isProfileModeActive,
        Func<Task> onProfileRestored)
    {
        InitializeComponent();
        this.backupService = backupService;
        this.scheduler = scheduler;
        this.resolveInstances = resolveInstances;
        this.isProfileModeActive = isProfileModeActive;
        this.onProfileRestored = onProfileRestored;

        Loaded += async (_, _) => await RefreshAllAsync();
        Closing += (_, args) =>
        {
            if (activeCts is not null)
            {
                activeCts.Cancel();
                args.Cancel = true;
                BackupsStatusBanner.Text = "A cancelar operação em curso. Aguarde…";
            }
        };
        Closed += (_, _) =>
        {
            BackupsList.ItemsSource = null;
            BackupHistoryList.ItemsSource = null;
            allBackups = [];
            allHistory = [];
        };
    }

    private async Task RefreshAllAsync()
    {
        var settings = await backupService.GetSettingsAsync();
        allBackups = await backupService.ListBackupsAsync();
        allHistory = await backupService.ListHistoryAsync();

        long totalBytes = allBackups.Sum(b => b.ArchiveSizeBytes);
        UsedSpaceCard.Text = totalBytes >= 1024 * 1024
            ? $"{totalBytes / (1024.0 * 1024.0):0.0} MiB"
            : $"{totalBytes / 1024.0:0.0} KiB";
        TotalBackupsCard.Text = allBackups.Count.ToString();
        var latestOk = allBackups.Where(b => b.IntegrityState == BackupIntegrityState.Verified)
            .OrderByDescending(b => b.CreatedAtUtc)
            .FirstOrDefault();
        LastSuccessCard.Text = latestOk is null ? "Nenhum verificado" : latestOk.CreatedAtUtc.LocalDateTime.ToString("g");
        StoragePathCard.Text = settings.StorageDirectory;
        StoragePathCard.ToolTip = settings.StorageDirectory;

        SchedDestBox.Text = settings.StorageDirectory;
        MaxCountBox.Text = settings.Retention.MaxCount?.ToString() ?? "";
        MaxAgeDaysBox.Text = settings.Retention.MaxAgeDays?.ToString() ?? "";
        MaxSizeMbBox.Text = settings.Retention.MaxTotalBytes is long mb ? (mb / (1024 * 1024)).ToString() : "";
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

    private void BackupFilterChanged(object sender, EventArgs e) => ApplyBackupFilter();
    private void HistoryFilterChanged(object sender, EventArgs e) => ApplyHistoryFilter();
    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private async Task RunOpAsync(Func<IProgress<string>, CancellationToken, Task> work)
    {
        if (activeCts is not null)
        {
            MessageBox.Show(this, "Já existe uma operação de backup em curso.", "Operação em curso", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        activeCts = new CancellationTokenSource();
        CreateBackupBtn.IsEnabled = ImportBackupFileBtn.IsEnabled = ChangeBackupDirBtn.IsEnabled = false;
        CancelBackupOpBtn.IsEnabled = true;
        BackupProgressBar.IsIndeterminate = true;
        var progress = new Progress<string>(msg => Dispatcher.InvokeAsync(() => BackupsStatusBanner.Text = msg));

        try
        {
            await work(progress, activeCts.Token);
            await RefreshAllAsync();
        }
        catch (OperationCanceledException)
        {
            BackupsStatusBanner.Text = "Operação cancelada com segurança.";
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            BackupsStatusBanner.Text = ex.Message;
            await RefreshAllAsync();
            MessageBox.Show(this, ex.Message, "Backups", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            activeCts.Dispose();
            activeCts = null;
            BackupProgressBar.IsIndeterminate = false;
            CreateBackupBtn.IsEnabled = ImportBackupFileBtn.IsEnabled = ChangeBackupDirBtn.IsEnabled = true;
            CancelBackupOpBtn.IsEnabled = false;
        }
    }

    private void CancelOpClick(object sender, RoutedEventArgs e) => activeCts?.Cancel();

    private async void CreateBackupClick(object sender, RoutedEventArgs e)
    {
        var settings = await backupService.GetSettingsAsync();
        var dlg = new CreateBackupDialog(this, resolveInstances(), settings.StorageDirectory);
        if (dlg.ShowDialog() != true || dlg.Result is null) return;

        await RunOpAsync(async (progress, token) =>
        {
            var created = await Task.Run(() => backupService.CreateBackupAsync(dlg.Result, progress, token), token);
            BackupsStatusBanner.Text = $"Backup '{created.Name}' criado e verificado ({created.ArchiveSizeBytes / 1024.0:0.0} KiB).";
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
        if (dlg.ShowDialog(this) != true) return;
        await ExecuteRestoreWizardAsync(dlg.FileName);
    }

    private async void ChangeStorageDirClick(object sender, RoutedEventArgs e)
    {
        var settings = await backupService.GetSettingsAsync();
        var dlg = new OpenFolderDialog { Title = "Diretório de armazenamento dos backups", InitialDirectory = settings.StorageDirectory };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            await backupService.SaveSettingsAsync(settings with { StorageDirectory = dlg.FolderName });
            BackupsStatusBanner.Text = $"Diretório de backups atualizado para: {dlg.FolderName}";
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            MessageBox.Show(this, ex.Message, "Diretório inválido", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void VerifyItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackupCatalogEntry entry }) return;
        await RunOpAsync(async (progress, token) =>
        {
            progress.Report($"A verificar SHA-256 de '{entry.Name}'…");
            var res = await Task.Run(() => backupService.VerifyBackupAsync(entry.FilePath, token), token);
            BackupsStatusBanner.Text = $"{entry.Name}: {res.State} — {res.Summary}";
            if (res.State != BackupIntegrityState.Verified)
                MessageBox.Show(this, res.Summary, "Falha de integridade", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            MessageBox.Show(this, "O restauro requer o Perfil V2 ativo (bloqueado no modo de demonstração).", "Modo de demonstração", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new RestoreBackupDialog(this, backupService, backupPath);
        if (dlg.ShowDialog() != true || dlg.Result is null) return;

        await RunOpAsync(async (progress, token) =>
        {
            var res = await Task.Run(() => backupService.RestoreBackupAsync(backupPath, dlg.Result, progress, token), token);
            await onProfileRestored();
            string credNote = res.CredentialsRequiringReconfiguration.Count == 0
                ? ""
                : "\n\nCredenciais a reconfigurar:\n• " + string.Join("\n• ", res.CredentialsRequiringReconfiguration);
            BackupsStatusBanner.Text = res.Message;
            MessageBox.Show(this, res.Message + credNote, "Restauro concluído", MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    private async void ExportItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackupCatalogEntry entry }) return;

        string? passphrase = PromptPortablePassphrase();
        if (passphrase is null && MessageBox.Show(this, "Exportar no modo portátil sem credenciais (recomendado)?\n\nClique 'Não' para cancelar.", "Exportação portátil", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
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
        if (save.ShowDialog(this) != true) return;

        await RunOpAsync(async (progress, token) =>
        {
            var exported = await Task.Run(() => backupService.ExportBackupAsync(entry.FilePath, save.FileName, mode, passphrase, progress, token), token);
            BackupsStatusBanner.Text = $"Exportado '{exported.FilePath}' ({mode}).";
        });
    }

    private string? PromptPortablePassphrase()
    {
        var pwBox = new PasswordBox { Margin = new Thickness(0, 8, 0, 10) };
        var ok = new Button { Content = "Cifrar c/ palavra-passe", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(8, 0, 0, 0) };
        var skip = new Button { Content = "Exportar sem credenciais", IsCancel = true, Padding = new Thickness(10, 5, 10, 5) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(skip);
        row.Children.Add(ok);
        var stack = new StackPanel { Margin = new Thickness(16) };
        stack.Children.Add(new TextBlock { Text = "Opcional: indique uma palavra-passe (mín. 8 caracteres) para exportar credenciais cifradas com AES-256-GCM:", TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(pwBox);
        stack.Children.Add(row);

        var dialog = new Window
        {
            Title = "Opções de exportação portátil",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Content = stack,
            Background = (Brush)FindResource("Surface"),
            Foreground = Brushes.White,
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
            MessageBox.Show(this, "Desproteja primeiro este backup antes de o remover.", "Backup protegido", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show(this, $"Remover definitivamente '{entry.Name}' do disco?", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        await backupService.DeleteBackupAsync(entry.Id);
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
                AutoRecoveryPointsCheck.IsChecked == true);

            await backupService.SaveSettingsAsync(nextSettings);

            if (scheduler is not null)
            {
                var days = SchedFreqCombo.SelectedIndex == 0
                    ? Array.Empty<DayOfWeek>()
                    : SchedDaysPanel.Children.OfType<CheckBox>()
                        .Where(c => c.IsChecked == true && int.TryParse(c.Tag?.ToString(), out _))
                        .Select(c => (DayOfWeek)int.Parse(c.Tag!.ToString()!))
                        .ToArray();

                await scheduler.UpsertTaskAsync(new AutomationTaskDefinition(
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
                    null));
            }

            BackupsStatusBanner.Text = "Configuração de retenção e agendamento guardada.";
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or IOException)
        {
            MessageBox.Show(this, ex.Message, "Configuração inválida", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
