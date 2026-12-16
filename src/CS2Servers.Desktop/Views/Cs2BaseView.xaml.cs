using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Services;
using Microsoft.Win32;

namespace CS2Servers.Desktop.Views;

public partial class Cs2BaseView : UserControl, IModuleView
{
    private const int MaxConsoleLines = 300;

    private readonly Func<HttpClient?> resolveHttp;
    private readonly Action onBaseChanged;
    private readonly ObservableCollection<string> consoleLines = [];

    private CancellationTokenSource? activeOpCts;
    private CancellationTokenSource? inspectCts;
    private bool disposed;
    private bool hasLoadedOnce;

    private string? cachedSizeRoot;
    private DateTime cachedManifestWriteUtc;
    private long? cachedBaseBytes;

    public Cs2BaseView(Func<HttpClient?> resolveHttp, Action onBaseChanged)
    {
        InitializeComponent();
        this.resolveHttp = resolveHttp;
        this.onBaseChanged = onBaseChanged;

        PathBox.Text = InstallationPathStore.SelectedRoot;
        SteamCmdConsoleList.ItemsSource = consoleLines;
    }

    public bool HasActiveOperation => activeOpCts is not null;
    public string ActiveOperationDescription => "Instalação / verificação da Base CS2 e SteamCMD";
    public event Action? ActiveOperationCompleted;

    public void SaveUiState(ModuleUiStateCache cache)
    {
        // O caminho da base é gerido em InstallationPathStore; nada transitório a guardar além do estado atual.
    }

    public void RestoreUiState(ModuleUiStateCache cache)
    {
    }

    public void OnNavigatedTo()
    {
        if (disposed) return;
        if (!hasLoadedOnce)
        {
            hasLoadedOnce = true;
            PathBox.Text = InstallationPathStore.SelectedRoot;
        }
        _ = RefreshAsync();
    }

    public void OnNavigatedFrom()
    {
        // Preserva operações e transferências em curso quando o utilizador muda de página.
    }

    public void ApplyResponsiveLayout(double centralWidth, double centralHeight)
    {
        BaseKpiGrid.Columns = centralWidth < 460 ? 1 : (centralWidth < 740 ? 2 : 4);
        IntegrityComponentsGrid.Columns = centralWidth < 760 ? 1 : 2;
    }

    public void CancelActiveOperation()
    {
        activeOpCts?.Cancel();
    }

    public async Task RefreshAsync()
    {
        if (disposed) return;

        inspectCts?.Cancel();
        inspectCts?.Dispose();
        inspectCts = new CancellationTokenSource();
        var token = inspectCts.Token;

        string root = PathBox.Text;
        var installation = Installation.TryCreate(root, out string? error);
        if (installation is null)
        {
            StatusKpiCard.Value = "Caminho inválido";
            StatusKpiCard.Subtitle = error ?? "Verifique o diretório escolhido";
            StatusKpiCard.AccentBrush = ResBrush("StatusError");
            BuildKpiCard.Value = "Desconhecido";
            SizeKpiCard.Value = "Desconhecido";
            FreeSpaceKpiCard.Value = "Desconhecido";
            SetBadge(RootBadge, RootBadgeText, "Inválido", "StatusError", "StatusErrorSubtle");
            SetBadge(ExeBadge, ExeBadgeText, "Indisponível", "StatusError", "StatusErrorSubtle");
            SetBadge(ManifestBadge, ManifestBadgeText, "Indisponível", "StatusError", "StatusErrorSubtle");
            SetBadge(SteamCmdBadge, SteamCmdBadgeText, "Indisponível", "StatusError", "StatusErrorSubtle");
            InstallDetailsText.Text = error ?? "Escolha uma subpasta válida e local para a V2.";
            if (activeOpCts is null)
                InstallStateText.Text = error ?? "Caminho inválido.";
            InstallHistoryList.ItemsSource = Array.Empty<string>();
            UpdateFrameworkLabels(null);
            return;
        }

        try
        {
            var info = await Task.Run(() => installation.InspectAsync(token), token);
            if (disposed || token.IsCancellationRequested) return;

            double freeGiB = info.AvailableFreeBytes / (1024.0 * 1024 * 1024);
            double reqGiB = info.RequiredFreeBytes / (1024.0 * 1024 * 1024);

            if (info.IsBaseVerified)
            {
                StatusKpiCard.Value = "Verificada";
                StatusKpiCard.Subtitle = "Base V2 pronta a executar";
                StatusKpiCard.AccentBrush = ResBrush("StatusSuccess");
            }
            else if (info.OperationStatus.StartsWith("Operação anterior interrompida", StringComparison.Ordinal))
            {
                StatusKpiCard.Value = "Interrompida";
                StatusKpiCard.Subtitle = "Necessita de nova verificação";
                StatusKpiCard.AccentBrush = ResBrush("StatusWarning");
            }
            else if (info.SteamCmdPresent)
            {
                StatusKpiCard.Value = "Pendente";
                StatusKpiCard.Subtitle = "SteamCMD pronto · falta validar CS2";
                StatusKpiCard.AccentBrush = ResBrush("StatusWarning");
            }
            else
            {
                StatusKpiCard.Value = "Não instalada";
                StatusKpiCard.Subtitle = "SteamCMD e CS2 ausentes";
                StatusKpiCard.AccentBrush = ResBrush("TextSecondary");
            }

            BuildKpiCard.Value = string.IsNullOrWhiteSpace(info.BuildId) ? "Desconhecido" : info.BuildId;
            BuildKpiCard.Subtitle = info.ManifestValid ? "Manifesto 730 válido" : "Manifesto ausente ou incompleto";

            FreeSpaceKpiCard.Value = $"{freeGiB:F1} GiB";
            FreeSpaceKpiCard.Subtitle = $"Mínimo exigido: {reqGiB:F0} GiB";
            FreeSpaceKpiCard.AccentBrush = info.AvailableFreeBytes >= info.RequiredFreeBytes
                ? ResBrush("StatusSuccess")
                : ResBrush("StatusError");

            SetBadge(RootBadge, RootBadgeText,
                info.IsPreparedV2Root ? "Confirmada V2" : (Directory.Exists(info.Root) && Directory.EnumerateFileSystemEntries(info.Root).Any() ? "Não vazia (recusada)" : "Pronta a preparar"),
                info.IsPreparedV2Root ? "StatusSuccess" : "StatusWarning",
                info.IsPreparedV2Root ? "StatusSuccessSubtle" : "StatusWarningSubtle");

            SetBadge(ExeBadge, ExeBadgeText,
                info.Cs2ExecutablePresent ? "Presente" : "Ausente",
                info.Cs2ExecutablePresent ? "StatusSuccess" : "StatusWarning",
                info.Cs2ExecutablePresent ? "StatusSuccessSubtle" : "StatusWarningSubtle");

            SetBadge(ManifestBadge, ManifestBadgeText,
                info.ManifestValid ? $"Válido ({info.BuildId})" : (info.BuildId is not null ? $"Incompleto ({info.BuildId})" : "Ausente"),
                info.ManifestValid ? "StatusSuccess" : "StatusWarning",
                info.ManifestValid ? "StatusSuccessSubtle" : "StatusWarningSubtle");

            SetBadge(SteamCmdBadge, SteamCmdBadgeText,
                info.SteamCmdPresent ? "Instalado" : "Ausente",
                info.SteamCmdPresent ? "StatusSuccess" : "StatusWarning",
                info.SteamCmdPresent ? "StatusSuccessSubtle" : "StatusWarningSubtle");

            InstallDetailsText.Text = $"Pasta base: {installation.BaseDirectory}\nExecutável: {installation.Executable}";

            if (activeOpCts is null)
                InstallStateText.Text = info.OperationStatus;

            var histItems = (await installation.HistoryAsync())
                .Reverse()
                .Select(h => $"{h.Finished.LocalDateTime:g} · {h.Status} · {h.Message}")
                .ToArray();
            if (!disposed && !token.IsCancellationRequested)
                InstallHistoryList.ItemsSource = histItems;

            await RefreshSizeAsync(installation, token);
            await RefreshComponentsAsync(installation, token);
        }
        catch (OperationCanceledException)
        {
            // Atualização substituída ou vista fechada.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!disposed && activeOpCts is null)
                InstallStateText.Text = ex.Message;
        }
    }

    private async Task RefreshSizeAsync(Installation installation, CancellationToken token)
    {
        if (!Directory.Exists(installation.BaseDirectory))
        {
            cachedSizeRoot = null;
            cachedBaseBytes = null;
            SizeKpiCard.Value = "Desconhecido";
            SizeKpiCard.Subtitle = "Diretório base ainda não existe";
            return;
        }

        DateTime manifestUtc = File.Exists(installation.ManifestPath)
            ? File.GetLastWriteTimeUtc(installation.ManifestPath)
            : DateTime.MinValue;

        if (string.Equals(cachedSizeRoot, installation.BaseDirectory, StringComparison.OrdinalIgnoreCase)
            && cachedManifestWriteUtc == manifestUtc
            && cachedBaseBytes is long cached)
        {
            ApplyBaseSize(cached);
            return;
        }

        SizeKpiCard.Value = "A calcular…";
        long bytes = await Task.Run(() => ComputeDirectoryBytes(installation.BaseDirectory, token), token);
        if (disposed || token.IsCancellationRequested) return;

        cachedSizeRoot = installation.BaseDirectory;
        cachedManifestWriteUtc = manifestUtc;
        cachedBaseBytes = bytes;
        ApplyBaseSize(bytes);
    }

    private void ApplyBaseSize(long bytes)
    {
        double gib = bytes / (1024.0 * 1024.0 * 1024.0);
        SizeKpiCard.Value = $"{gib:F2} GiB";
        SizeKpiCard.Subtitle = "Diretório partilhado cs2-base";
    }

    private static long ComputeDirectoryBytes(string root, CancellationToken token)
    {
        long total = 0;
        var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
        foreach (string file in Directory.EnumerateFiles(root, "*", opts))
        {
            token.ThrowIfCancellationRequested();
            try { total += new FileInfo(file).Length; }
            catch { }
        }
        return total;
    }

    private async Task RefreshComponentsAsync(Installation installation, CancellationToken token)
    {
        var http = resolveHttp();
        if (http is null)
        {
            UpdateFrameworkLabels(null);
            return;
        }

        try
        {
            var fwService = new FrameworkManagerService(http);
            var statuses = await fwService.InspectAsync(installation, null, token);
            if (!disposed && !token.IsCancellationRequested)
                UpdateFrameworkLabels(statuses);
        }
        catch
        {
            if (!disposed)
                UpdateFrameworkLabels(null);
        }
    }

    private void UpdateFrameworkLabels(IReadOnlyList<FrameworkStatus>? statuses)
    {
        if (statuses is null)
        {
            MetamodComponentText.Text = "Desconhecido";
            CssComponentText.Text = "Desconhecido";
            Cs2FixesComponentText.Text = "Desconhecido";
            return;
        }

        ApplyFwLabel(MetamodComponentText, statuses.FirstOrDefault(f => f.Kind == FrameworkKind.MetamodSource));
        ApplyFwLabel(CssComponentText, statuses.FirstOrDefault(f => f.Kind == FrameworkKind.CounterStrikeSharp));
        ApplyFwLabel(Cs2FixesComponentText, statuses.FirstOrDefault(f => f.Kind == FrameworkKind.Cs2Fixes));
    }

    private void ApplyFwLabel(TextBlock label, FrameworkStatus? status)
    {
        if (status is null)
        {
            label.Text = "Desconhecido";
            label.Foreground = ResBrush("TextSecondary");
            return;
        }
        if (!status.IsInstalled)
        {
            label.Text = "Não instalado";
            label.Foreground = ResBrush("TextSecondary");
            return;
        }
        label.Text = string.IsNullOrWhiteSpace(status.InstalledVersion)
            ? "Instalado"
            : $"Instalado ({status.InstalledVersion})";
        label.Foreground = ResBrush("StatusSuccess");
    }

    private void SetBadge(Border border, TextBlock label, string text, string fgKey, string bgKey)
    {
        label.Text = text;
        label.Foreground = ResBrush(fgKey);
        border.BorderBrush = ResBrush(fgKey);
        border.Background = ResBrush(bgKey);
    }

    private Brush ResBrush(string key) => TryFindResource(key) as Brush ?? Brushes.White;

    private void AppendConsoleLine(string text)
    {
        if (disposed || string.IsNullOrWhiteSpace(text)) return;
        consoleLines.Add($"[{DateTime.Now:HH:mm:ss}] {text.TrimEnd()}");
        while (consoleLines.Count > MaxConsoleLines)
            consoleLines.RemoveAt(0);
        if (SteamCmdConsoleList.Items.Count > 0)
            SteamCmdConsoleList.ScrollIntoView(SteamCmdConsoleList.Items[^1]);
    }

    private async void ChoosePathClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog();
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
        {
            PathBox.Text = picker.FolderName;
            await RefreshAsync();
        }
    }

    private async void InspectPathClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void StartInstallClick(object sender, RoutedEventArgs e)
    {
        if (activeOpCts is not null) return;
        try
        {
            var installation = new Installation(PathBox.Text);
            installation.PrepareRoot();
            await InstallationPathStore.SaveSelectedRootAsync(installation.Root);

            activeOpCts = new CancellationTokenSource();
            StartInstallBtn.IsEnabled = PathBox.IsEnabled = ChoosePathBtn.IsEnabled = InspectPathBtn.IsEnabled = false;
            CancelInstallBtn.IsEnabled = true;
            InstallProgressBar.IsIndeterminate = true;
            AppendConsoleLine($"A iniciar operação na raiz V2 '{installation.Root}'…");

            var progress = new Progress<string>(text =>
            {
                if (disposed) return;
                Dispatcher.InvokeAsync(() =>
                {
                    if (disposed) return;
                    InstallStateText.Text = text;
                    AppendConsoleLine(text);
                });
            });

            var result = await Task.Run(() => installation.InstallAsync(progress, activeOpCts.Token));
            cachedSizeRoot = null;
            if (!disposed)
            {
                InstallStateText.Text = $"{result.Status} — {result.Message}";
                AppendConsoleLine($"{result.Status}: {result.Message}");
            }
            onBaseChanged();
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            string msg = ex is IOException
                ? ex.Message
                : "Não foi possível iniciar. Verifique o caminho, o acesso e operações em curso.";
            if (!disposed)
            {
                InstallStateText.Text = msg;
                AppendConsoleLine($"Erro: {msg}");
            }
        }
        finally
        {
            activeOpCts?.Dispose();
            activeOpCts = null;
            if (!disposed)
            {
                InstallProgressBar.IsIndeterminate = false;
                InstallProgressBar.Value = 0;
                StartInstallBtn.IsEnabled = PathBox.IsEnabled = ChoosePathBtn.IsEnabled = InspectPathBtn.IsEnabled = true;
                CancelInstallBtn.IsEnabled = false;
            }
            ActiveOperationCompleted?.Invoke();
        }
    }

    private void CancelInstallClick(object sender, RoutedEventArgs e)
    {
        if (activeOpCts is null) return;
        InstallStateText.Text = "A cancelar operação SteamCMD…";
        AppendConsoleLine("Cancelamento solicitado pelo utilizador.");
        activeOpCts.Cancel();
    }

    private void OpenFolderClick(object sender, RoutedEventArgs e)
    {
        string target = Directory.Exists(PathBox.Text)
            ? PathBox.Text
            : InstallationPathStore.DefaultRoot;
        if (Directory.Exists(target))
            Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
    }

    private void CopyConsoleClick(object sender, RoutedEventArgs e)
    {
        if (consoleLines.Count == 0) return;
        Clipboard.SetText(string.Join(Environment.NewLine, consoleLines));
    }

    private void ClearConsoleClick(object sender, RoutedEventArgs e) => consoleLines.Clear();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        activeOpCts?.Cancel();
        activeOpCts?.Dispose();
        activeOpCts = null;
        inspectCts?.Cancel();
        inspectCts?.Dispose();
        inspectCts = null;
        SteamCmdConsoleList.ItemsSource = null;
        InstallHistoryList.ItemsSource = null;
        consoleLines.Clear();
        ActiveOperationCompleted = null;
    }
}
