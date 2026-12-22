using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;
using Microsoft.Win32;

namespace CS2Servers.Desktop.Views;

public partial class Cs2BaseView : UserControl, IModuleView
{
    private const int MaxConsoleLines = 300;

    private readonly Func<HttpClient?> resolveHttp;
    private readonly Action onBaseChanged;
    private readonly Action? onOpenExtensions;
    private readonly SteamCmdConsoleBuffer consoleBuffer = new(MaxConsoleLines);
    private readonly DispatcherTimer copyFeedbackTimer;

    private CancellationTokenSource? activeOpCts;
    private CancellationTokenSource? inspectCts;
    private bool disposed;
    private bool hasLoadedOnce;
    private bool isConsoleExpanded;
    private bool isCancelling;

    private BasePathSafetyAssessment? lastSafety;
    private InstallationInspection? lastInspection;
    private SteamCmdProgressSnapshot? lastActiveProgress;
    private Cs2BaseOperationPhase lastObservedPhase = Cs2BaseOperationPhase.None;

    private string? cachedSizeRoot;
    private DateTime cachedManifestWriteUtc;
    private long? cachedBaseBytes;

    public Cs2BaseView(Func<HttpClient?> resolveHttp, Action onBaseChanged, Action? onOpenExtensions = null)
    {
        InitializeComponent();
        this.resolveHttp = resolveHttp;
        this.onBaseChanged = onBaseChanged;
        this.onOpenExtensions = onOpenExtensions;

        copyFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        copyFeedbackTimer.Tick += (_, _) =>
        {
            copyFeedbackTimer.Stop();
            PathCopiedFeedback.Visibility = Visibility.Collapsed;
        };

        PathBox.Text = InstallationPathStore.SelectedRoot;
        UpdateConsoleView();
    }

    public bool HasActiveOperation => activeOpCts is not null;
    public string ActiveOperationDescription => "Instalação / verificação da Base CS2 e SteamCMD";
    public bool IsConsoleExpanded => isConsoleExpanded;
    public SteamCmdConsoleBuffer ConsoleBuffer => consoleBuffer;
    public event Action? ActiveOperationCompleted;

    public void SaveUiState(ModuleUiStateCache cache)
    {
        // O caminho da base é gerido em InstallationPathStore.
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
        bool stackHero = centralWidth < 660;
        if (stackHero)
        {
            HeroActionsColumn.Width = new GridLength(0);
            Grid.SetRow(HeroActionsPanel, 1);
            Grid.SetColumn(HeroActionsPanel, 0);
            Grid.SetColumnSpan(HeroActionsPanel, 2);
            HeroActionsPanel.HorizontalAlignment = HorizontalAlignment.Left;
            HeroActionsPanel.Margin = new Thickness(0, 12, 0, 0);
            HeroStatusInfo.Margin = new Thickness(0);
        }
        else
        {
            HeroActionsColumn.Width = GridLength.Auto;
            Grid.SetRow(HeroActionsPanel, 0);
            Grid.SetColumn(HeroActionsPanel, 1);
            Grid.SetColumnSpan(HeroActionsPanel, 1);
            HeroActionsPanel.HorizontalAlignment = HorizontalAlignment.Right;
            HeroActionsPanel.Margin = new Thickness(0);
            HeroStatusInfo.Margin = new Thickness(0, 0, 16, 0);
        }

        StepperGrid.Columns = centralWidth < 430 ? 1 : (centralWidth < 700 ? 2 : 4);
        PathStorageGrid.Columns = centralWidth < 760 ? 1 : 2;
        DetailsExtensionsGrid.Columns = centralWidth < 760 ? 1 : 2;
    }

    public void CancelActiveOperation()
    {
        if (activeOpCts is null || isCancelling) return;
        isCancelling = true;
        activeOpCts.Cancel();
        ApplyDerivedState(Cs2BasePresentationModel.Evaluate(
            lastSafety, lastInspection, isInspecting: false, isOperating: true, lastActiveProgress, isCancelling: true, invalidPathError: null, lastObservedPhase));
    }

    public void FocusConsoleSearchBox()
    {
        SetConsoleExpanded(true);
        ConsoleSearchBox.Focus();
        ConsoleSearchBox.SelectAll();
    }

    public void SetConsoleExpanded(bool expanded)
    {
        isConsoleExpanded = expanded;
        ConsoleContentPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleConsoleLabel.Text = expanded ? "Ocultar consola" : "Mostrar consola";
        ToggleConsoleChevron.Text = expanded ? "\uE70E" : "\uE70D";
        UpdateConsoleView();
    }

    public void ApplyStateForPreview(
        BasePathSafetyAssessment? safety,
        InstallationInspection? info,
        bool isInspecting = false,
        bool isOperating = false,
        SteamCmdProgressSnapshot? activeProgress = null,
        bool isCancellingState = false,
        string? invalidPathError = null,
        Cs2BaseOperationPhase lastPhase = Cs2BaseOperationPhase.None)
    {
        lastSafety = safety;
        lastInspection = info;
        lastActiveProgress = activeProgress;
        isCancelling = isCancellingState;
        lastObservedPhase = lastPhase;
        var state = Cs2BasePresentationModel.Evaluate(
            safety, info, isInspecting, isOperating, activeProgress, isCancellingState, invalidPathError, lastPhase);
        ApplyDerivedState(state);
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
            lastSafety = null;
            lastInspection = null;
            ApplyDerivedState(Cs2BasePresentationModel.Evaluate(
                safety: null,
                info: null,
                isInspecting: false,
                isOperating: activeOpCts is not null,
                lastActiveProgress,
                isCancelling,
                invalidPathError: error ?? "Caminho inválido para a base CS2 da V2."));
            SizeValueText.Text = "Desconhecido";
            SizeSubtitleText.Text = "Caminho inválido";
            FreeSpaceValueText.Text = "Desconhecido";
            FreeSpaceSubtitleText.Text = error ?? "Verifique o diretório escolhido";
            FreeSpaceValueText.Foreground = ResBrush("TextPrimary");
            InstallDetailsText.Text = error ?? "Escolha uma subpasta válida e local para a V2.";
            BaseSafetyBanner.Visibility = Visibility.Visible;
            BaseSafetyBanner.BorderBrush = ResBrush("StatusError");
            BaseSafetyBanner.Background = ResBrush("StatusErrorSubtle");
            BaseSafetyBannerText.Foreground = ResBrush("StatusError");
            BaseSafetyBannerText.Text = error ?? "Caminho inválido para a base CS2 da V2.";
            InstallHistoryList.ItemsSource = Array.Empty<string>();
            UpdateFrameworkLabels(null);
            return;
        }

        try
        {
            if (activeOpCts is null)
            {
                ApplyDerivedState(Cs2BasePresentationModel.Evaluate(
                    safety: null,
                    info: null,
                    isInspecting: true,
                    isOperating: false,
                    activeProgress: null,
                    isCancelling: false,
                    invalidPathError: null));
            }

            var info = await Task.Run(() => installation.InspectAsync(token), token);
            if (disposed || token.IsCancellationRequested) return;

            var safety = installation.AssessSafety();
            lastSafety = safety;
            lastInspection = info;

            var derived = Cs2BasePresentationModel.Evaluate(
                safety, info, isInspecting: false, isOperating: activeOpCts is not null, lastActiveProgress, isCancelling, invalidPathError: null, lastObservedPhase);
            ApplyDerivedState(derived);

            double freeGiB = info.AvailableFreeBytes / (1024.0 * 1024 * 1024);
            double reqGiB = info.RequiredFreeBytes / (1024.0 * 1024 * 1024);
            FreeSpaceValueText.Text = $"{freeGiB:F1} GiB";
            FreeSpaceSubtitleText.Text = $"Mínimo exigido: {reqGiB:F0} GiB";
            FreeSpaceValueText.Foreground = info.AvailableFreeBytes >= info.RequiredFreeBytes
                ? ResBrush("StatusSuccess")
                : ResBrush("StatusError");

            if (safety.Status is BasePathSafetyStatus.BlockedV1Path or BasePathSafetyStatus.UncertainOwnership or BasePathSafetyStatus.InvalidPath)
            {
                BaseSafetyBanner.Visibility = Visibility.Visible;
                BaseSafetyBanner.BorderBrush = ResBrush("StatusError");
                BaseSafetyBanner.Background = ResBrush("StatusErrorSubtle");
                BaseSafetyBannerText.Foreground = ResBrush("StatusError");
                BaseSafetyBannerText.Text = safety.Message;
            }
            else if (safety.Status == BasePathSafetyStatus.RecognizedV2Residual)
            {
                BaseSafetyBanner.Visibility = Visibility.Visible;
                BaseSafetyBanner.BorderBrush = ResBrush("StatusWarning");
                BaseSafetyBanner.Background = ResBrush("StatusWarningSubtle");
                BaseSafetyBannerText.Foreground = ResBrush("StatusWarning");
                BaseSafetyBannerText.Text = safety.Message;
            }
            else
            {
                BaseSafetyBanner.Visibility = Visibility.Collapsed;
            }

            bool v1DirectExePresent = safety.Status == BasePathSafetyStatus.BlockedV1Path
                && File.Exists(Path.Combine(installation.Root, "game", "bin", "win64", "cs2.exe"));
            InstallDetailsText.Text = safety.Status == BasePathSafetyStatus.BlockedV1Path
                ? $"Operações nesta base estão bloqueadas para proteger a instalação V1.\nPasta selecionada: {installation.Root}"
                    + (info.Cs2ExecutablePresent || v1DirectExePresent
                        ? "\nFicheiros CS2 detetados (apenas informativo — não usados pela V2)."
                        : string.Empty)
                : $"Pasta base: {installation.BaseDirectory}\nExecutável: {installation.Executable}";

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

    private void ApplyDerivedState(Cs2BaseDerivedState state)
    {
        var (fgKey, bgKey) = ToneToKeys(state.StatusTone);
        StatusTitleText.Text = state.PrimaryStatusTitle;
        StatusSubtitleText.Text = state.PrimaryStatusSubtitle;
        InstallStateText.Text = state.OperationalMessage;
        SetBadge(StatusHeroPill, StatusHeroPillText, state.PrimaryStatusTitle, fgKey, bgKey);

        BuildValueText.Text = state.BuildValue;
        BuildSubtitleText.Text = state.BuildSubtitle;
        BuildInlinePillText.Text = string.Equals(state.BuildValue, "Desconhecido", StringComparison.Ordinal)
            ? "AppID 730"
            : $"AppID 730 · build {state.BuildValue}";

        StartInstallBtn.Content = state.PrimaryActionLabel;
        StartInstallBtn.IsEnabled = state.PrimaryActionEnabled;
        StartInstallBtn.Visibility = state.ShowPrimaryAction ? Visibility.Visible : Visibility.Collapsed;
        InspectPathBtn.Visibility = state.ShowInspectAction ? Visibility.Visible : Visibility.Collapsed;
        InspectFailureBtn.Visibility = state.ShowInspectFailureAction ? Visibility.Visible : Visibility.Collapsed;
        CancelInstallBtn.Visibility = state.ShowCancelAction ? Visibility.Visible : Visibility.Collapsed;
        CancelInstallBtn.IsEnabled = state.ShowCancelAction && !isCancelling;

        ActiveOperationPanel.Visibility = state.ShowActiveOperationPanel ? Visibility.Visible : Visibility.Collapsed;
        if (state.ShowActiveOperationPanel)
        {
            ActivePhaseBadgeText.Text = state.ActivePhaseBadge;
            ActiveProgressCaptionText.Text = state.ActiveProgressCaption;
            InstallProgressBar.IsIndeterminate = state.IsIndeterminate;
            InstallProgressBar.Value = state.ActivePercent ?? 0;
        }
        else
        {
            InstallProgressBar.IsIndeterminate = false;
            InstallProgressBar.Value = 0;
        }

        PathBox.IsEnabled = !state.LockPathControls;
        ChoosePathBtn.IsEnabled = !state.LockPathControls;
        UseDefaultV2BaseBtn.IsEnabled = !state.LockPathControls;
        PathLockedBanner.Visibility = state.ShowActiveOperationPanel ? Visibility.Visible : Visibility.Collapsed;

        ApplyToneBadge(RootBadge, RootBadgeText, state.RootBadgeLabel, state.RootBadgeTone);
        ApplyToneBadge(SteamCmdBadge, SteamCmdBadgeText, state.SteamCmdBadgeLabel, state.SteamCmdBadgeTone);
        ApplyToneBadge(ExeBadge, ExeBadgeText, state.ExeBadgeLabel, state.ExeBadgeTone);
        ApplyToneBadge(ManifestBadge, ManifestBadgeText, state.ManifestBadgeLabel, state.ManifestBadgeTone);

        if (state.Steps.Count == 4)
        {
            ApplyStep(Step1Card, Step1Dot, Step1IndexText, Step1StatusText, state.Steps[0]);
            ApplyStep(Step2Card, Step2Dot, Step2IndexText, Step2StatusText, state.Steps[1]);
            ApplyStep(Step3Card, Step3Dot, Step3IndexText, Step3StatusText, state.Steps[2]);
            ApplyStep(Step4Card, Step4Dot, Step4IndexText, Step4StatusText, state.Steps[3]);
        }
    }

    private void ApplyStep(Border card, Border dot, TextBlock indexText, TextBlock statusText, Cs2BaseStepInfo info)
    {
        statusText.Text = info.StatusLabel;
        switch (info.Status)
        {
            case Cs2BaseStepStatus.Completed:
                card.BorderBrush = ResBrush("StatusSuccess");
                card.Background = ResBrush("StatusSuccessSubtle");
                dot.Background = ResBrush("StatusSuccess");
                dot.BorderBrush = ResBrush("StatusSuccess");
                indexText.Text = "✓";
                indexText.Foreground = ResBrush("AccentOnPrimary");
                statusText.Foreground = ResBrush("StatusSuccess");
                break;
            case Cs2BaseStepStatus.Active:
                card.BorderBrush = ResBrush("AccentPrimary");
                card.Background = ResBrush("AccentPrimarySubtle");
                dot.Background = ResBrush("AccentPrimary");
                dot.BorderBrush = ResBrush("AccentPrimary");
                indexText.Text = info.Index.ToString();
                indexText.Foreground = ResBrush("AccentOnPrimary");
                statusText.Foreground = ResBrush("AccentPrimary");
                break;
            case Cs2BaseStepStatus.Cancelled:
                card.BorderBrush = ResBrush("StatusWarning");
                card.Background = ResBrush("StatusWarningSubtle");
                dot.Background = ResBrush("BgCard");
                dot.BorderBrush = ResBrush("StatusWarning");
                indexText.Text = "!";
                indexText.Foreground = ResBrush("StatusWarning");
                statusText.Foreground = ResBrush("StatusWarning");
                break;
            case Cs2BaseStepStatus.Failed:
            case Cs2BaseStepStatus.Blocked:
                card.BorderBrush = ResBrush("StatusError");
                card.Background = ResBrush("StatusErrorSubtle");
                dot.Background = ResBrush("BgCard");
                dot.BorderBrush = ResBrush("StatusError");
                indexText.Text = info.Status == Cs2BaseStepStatus.Failed ? "×" : "!";
                indexText.Foreground = ResBrush("StatusError");
                statusText.Foreground = ResBrush("StatusError");
                break;
            case Cs2BaseStepStatus.Pending:
                card.BorderBrush = ResBrush("BorderDefault");
                card.Background = ResBrush("BgInput");
                dot.Background = ResBrush("BgCard");
                dot.BorderBrush = ResBrush("AccentPrimary");
                indexText.Text = info.Index.ToString();
                indexText.Foreground = ResBrush("AccentPrimary");
                statusText.Foreground = ResBrush("TextPrimary");
                break;
            default:
                card.BorderBrush = ResBrush("BorderSubtle");
                card.Background = ResBrush("BgInput");
                dot.Background = ResBrush("BgCard");
                dot.BorderBrush = ResBrush("BorderDefault");
                indexText.Text = info.Index.ToString();
                indexText.Foreground = ResBrush("TextSecondary");
                statusText.Foreground = ResBrush("TextSecondary");
                break;
        }
    }

    private async Task RefreshSizeAsync(Installation installation, CancellationToken token)
    {
        if (!Directory.Exists(installation.BaseDirectory))
        {
            cachedSizeRoot = null;
            cachedBaseBytes = null;
            SizeValueText.Text = "Desconhecido";
            SizeSubtitleText.Text = "Diretório base ainda não existe";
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

        SizeValueText.Text = "A calcular…";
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
        SizeValueText.Text = $"{gib:F2} GiB";
        SizeSubtitleText.Text = "Diretório partilhado cs2-base";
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
            MetamodComponentText.Foreground = ResBrush("TextSecondary");
            CssComponentText.Text = "Desconhecido";
            CssComponentText.Foreground = ResBrush("TextSecondary");
            return;
        }

        ApplyFwLabel(MetamodComponentText, statuses.FirstOrDefault(f => f.Kind == FrameworkKind.MetamodSource));
        ApplyFwLabel(CssComponentText, statuses.FirstOrDefault(f => f.Kind == FrameworkKind.CounterStrikeSharp));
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

    private static (string FgKey, string BgKey) ToneToKeys(string tone) => tone switch
    {
        "Success" => ("StatusSuccess", "StatusSuccessSubtle"),
        "Info" => ("StatusInfo", "StatusInfoSubtle"),
        "Warning" => ("StatusWarning", "StatusWarningSubtle"),
        "Error" => ("StatusError", "StatusErrorSubtle"),
        _ => ("TextSecondary", "BgInput")
    };

    private void ApplyToneBadge(Border border, TextBlock label, string text, string tone)
    {
        var (fgKey, bgKey) = ToneToKeys(tone);
        SetBadge(border, label, text, fgKey, bgKey);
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
        consoleBuffer.Append(text);
        UpdateConsoleView();
    }

    private void UpdateConsoleView()
    {
        var filtered = consoleBuffer.Filter(ConsoleSearchBox?.Text);
        if (SteamCmdConsoleList is not null)
        {
            SteamCmdConsoleList.ItemsSource = filtered;
            if (isConsoleExpanded && FollowConsoleCheck?.IsChecked == true && filtered.Count > 0)
                SteamCmdConsoleList.ScrollIntoView(filtered[^1]);
        }
        if (ConsoleSummaryText is not null)
            ConsoleSummaryText.Text = consoleBuffer.FormatSummary(isConsoleExpanded);
    }

    private void OnViewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ConsoleSearchBox.IsKeyboardFocused && !string.IsNullOrEmpty(ConsoleSearchBox.Text))
        {
            ConsoleSearchBox.Clear();
            e.Handled = true;
        }
    }

    private void ToggleConsoleClick(object sender, RoutedEventArgs e) => SetConsoleExpanded(!isConsoleExpanded);

    private void InspectFailureClick(object sender, RoutedEventArgs e)
    {
        SetConsoleExpanded(true);
        SteamCmdConsoleList.Focus();
        if (SteamCmdConsoleList.Items.Count > 0)
            SteamCmdConsoleList.ScrollIntoView(SteamCmdConsoleList.Items[^1]);
    }

    private void ConsoleSearchChanged(object sender, TextChangedEventArgs e) => UpdateConsoleView();

    private void OpenExtensionsClick(object sender, RoutedEventArgs e) => onOpenExtensions?.Invoke();

    private async void ChoosePathClick(object sender, RoutedEventArgs e)
    {
        if (activeOpCts is not null) return;
        var picker = new OpenFolderDialog();
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
        {
            PathBox.Text = picker.FolderName;
            await RefreshAsync();
        }
    }

    private async void InspectPathClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void UseDefaultV2BaseClick(object sender, RoutedEventArgs e)
    {
        if (activeOpCts is not null) return;
        PathBox.Text = InstallationPathStore.DefaultRoot;
        await RefreshAsync();
    }

    private void CopyPathClick(object sender, RoutedEventArgs e)
    {
        string text = PathBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            Clipboard.SetText(text);
            PathCopiedFeedback.Visibility = Visibility.Visible;
            copyFeedbackTimer.Stop();
            copyFeedbackTimer.Start();
        }
        catch { }
    }

    private async void StartInstallClick(object sender, RoutedEventArgs e)
    {
        if (activeOpCts is not null) return;
        try
        {
            var installation = new Installation(PathBox.Text);
            installation.PrepareRoot();
            await InstallationPathStore.SaveSelectedRootAsync(installation.Root);

            activeOpCts = new CancellationTokenSource();
            isCancelling = false;
            lastObservedPhase = Cs2BaseOperationPhase.PreparingSteamCmd;
            lastActiveProgress = SteamCmdProgressSnapshot.ParseProgressMessage("A transferir e preparar SteamCMD…");
            AppendConsoleLine($"A iniciar operação na raiz V2 '{installation.Root}'…");
            ApplyDerivedState(Cs2BasePresentationModel.Evaluate(
                lastSafety, lastInspection, isInspecting: false, isOperating: true, lastActiveProgress, isCancelling: false, invalidPathError: null, lastObservedPhase));

            var progress = new Progress<string>(text =>
            {
                if (disposed) return;
                Dispatcher.InvokeAsync(() =>
                {
                    if (disposed || activeOpCts is null) return;
                    var parsed = SteamCmdProgressSnapshot.ParseProgressMessage(text);
                    if (parsed.Phase != Cs2BaseOperationPhase.None)
                    {
                        lastActiveProgress = parsed;
                        lastObservedPhase = parsed.Phase;
                    }
                    AppendConsoleLine(text);
                    ApplyDerivedState(Cs2BasePresentationModel.Evaluate(
                        lastSafety, lastInspection, isInspecting: false, isOperating: true, lastActiveProgress, isCancelling, invalidPathError: null, lastObservedPhase));
                });
            });

            var result = await Task.Run(() => installation.InstallAsync(progress, activeOpCts.Token));
            cachedSizeRoot = null;
            if (!disposed)
            {
                AppendConsoleLine($"{result.Status}: {result.Message}");
            }
            onBaseChanged();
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
            isCancelling = false;
            lastActiveProgress = null;
            if (!disposed)
            {
                await RefreshAsync();
            }
            ActiveOperationCompleted?.Invoke();
        }
    }

    private void CancelInstallClick(object sender, RoutedEventArgs e)
    {
        if (activeOpCts is null || isCancelling) return;
        isCancelling = true;
        AppendConsoleLine("Cancelamento solicitado pelo utilizador.");
        activeOpCts.Cancel();
        ApplyDerivedState(Cs2BasePresentationModel.Evaluate(
            lastSafety, lastInspection, isInspecting: false, isOperating: true, lastActiveProgress, isCancelling: true, invalidPathError: null, lastObservedPhase));
    }

    private void OpenFolderClick(object sender, RoutedEventArgs e)
    {
        string target = Directory.Exists(PathBox.Text)
            ? PathBox.Text
            : Path.GetDirectoryName(PathBox.Text) ?? "";
        if (!string.IsNullOrWhiteSpace(target) && Directory.Exists(target))
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true }); }
            catch { }
        }
    }

    private void CopyConsoleClick(object sender, RoutedEventArgs e)
    {
        var items = consoleBuffer.Filter(ConsoleSearchBox.Text);
        if (items.Count == 0) return;
        try { Clipboard.SetText(string.Join(Environment.NewLine, items)); }
        catch { }
    }

    private void ClearConsoleClick(object sender, RoutedEventArgs e)
    {
        consoleBuffer.Clear();
        UpdateConsoleView();
    }

    public void Dispose()
    {
        disposed = true;
        copyFeedbackTimer.Stop();
        inspectCts?.Cancel();
        inspectCts?.Dispose();
        inspectCts = null;
        activeOpCts?.Cancel();
        activeOpCts?.Dispose();
        activeOpCts = null;
    }
}
