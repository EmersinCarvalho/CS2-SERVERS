using System.Diagnostics;
using System.Net.Http;
using CS2Servers.Contracts;
using CS2Servers.Core.Maintenance;

namespace CS2Servers.Core.SelfUpdate;

public sealed class SelfUpdateCoordinatorService : IAsyncDisposable
{
    private readonly string profileDirectory;
    private readonly string installDirectory;
    private readonly HttpClient http;
    private readonly TimeProvider timeProvider;
    private readonly TrustedPublicKeyRing keyRing;
    private readonly bool allowLoopbackTestChannel;
    private readonly SelfUpdateSettingsStore settingsStore;
    private readonly SelfUpdateStateStore stateStore;
    private readonly Func<CancellationToken, Task<bool>>? hasBlockingMaintenance;
    private readonly Action<string, IReadOnlyList<string>?>? launchUpdaterProcess;

    private readonly SemaphoreSlim checkGate = new(1, 1);
    private CancellationTokenSource? downloadCts;
    private SelfUpdateSettingsDto currentSettings = SelfUpdateSettingsStore.CreateDefaults();
    private SelfUpdateStateRecord currentState;
    private SelfUpdateManifest? latestManifest;
    private bool disposed;

    public event Action? StateChanged;

    public SelfUpdateCoordinatorService(
        string profileDirectory,
        string installDirectory,
        HttpClient httpClient,
        TrustedPublicKeyRing? keyRing = null,
        TimeProvider? timeProvider = null,
        bool allowLoopbackTestChannel = false,
        Func<CancellationToken, Task<bool>>? hasBlockingMaintenance = null,
        Action<string, IReadOnlyList<string>?>? launchUpdaterProcess = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.installDirectory = Path.GetFullPath(installDirectory);
        http = httpClient;
        this.keyRing = keyRing ?? TrustedPublicKeyRing.ProductionDefault();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.allowLoopbackTestChannel = allowLoopbackTestChannel;
        this.hasBlockingMaintenance = hasBlockingMaintenance;
        this.launchUpdaterProcess = launchUpdaterProcess ?? DefaultLaunchUpdater;
        settingsStore = new SelfUpdateSettingsStore(this.profileDirectory);
        stateStore = new SelfUpdateStateStore(this.profileDirectory);
        currentState = SelfUpdateStateRecord.CreateIdle(GetInstalledVersion(), this.installDirectory, this.timeProvider.GetUtcNow());
    }

    public async Task InitializeAsync(CancellationToken token = default)
    {
        currentSettings = await settingsStore.LoadAsync(token).ConfigureAwait(false);
        currentState = await stateStore.LoadAsync(GetInstalledVersion(), installDirectory, token).ConfigureAwait(false);
        latestManifest = currentState.Manifest;
        StateChanged?.Invoke();
    }

    public async Task OnSchedulerTickAsync(CancellationToken token = default)
    {
        if (disposed) return;
        var settings = await settingsStore.LoadAsync(token).ConfigureAwait(false);
        currentSettings = settings;

        if (settings.Policy == SelfUpdatePolicy.Manual || string.IsNullOrWhiteSpace(settings.ConfiguredChannelUrl))
            return;

        DateTimeOffset now = timeProvider.GetUtcNow();
        if (settings.NextCheckUtc.HasValue && now < settings.NextCheckUtc.Value)
            return;

        await CheckNowAsync(token).ConfigureAwait(false);
    }

    public async Task<SelfUpdateStatusDto> CheckNowAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!await checkGate.WaitAsync(0, token).ConfigureAwait(false))
            return GetStatusSnapshot();

        try
        {
            var settings = await settingsStore.LoadAsync(token).ConfigureAwait(false);
            currentSettings = settings;
            DateTimeOffset now = timeProvider.GetUtcNow();
            DateTimeOffset nextCheck = now.AddHours(settings.CheckIntervalHours);

            if (string.IsNullOrWhiteSpace(settings.ConfiguredChannelUrl) && !keyRing.IsProductionChannelConfigured)
            {
                currentSettings = await settingsStore.UpdateCheckMetadataAsync(now, nextCheck, null, token).ConfigureAwait(false);
                currentState = currentState with
                {
                    State = SelfUpdateOperationState.Idle,
                    SignatureStatus = SignatureStatus.ChannelNotConfigured,
                    PhaseMessage = "Nenhum canal oficial autenticado de produção configurado (verificação passiva).",
                    LastError = null
                };
                await stateStore.SaveAsync(currentState, token).ConfigureAwait(false);
                StateChanged?.Invoke();
                return GetStatusSnapshot();
            }

            string url = settings.ConfiguredChannelUrl!;
            var preparer = new SelfUpdatePackagePreparer(http);
            string installed = GetInstalledVersion();

            try
            {
                var fetch = await preparer.CheckManifestAsync(
                    url,
                    installed,
                    settings.Channel,
                    keyRing,
                    settings,
                    allowLoopbackTestChannel,
                    token).ConfigureAwait(false);

                currentSettings = await settingsStore.UpdateCheckMetadataAsync(now, nextCheck, fetch.ETag, token).ConfigureAwait(false);

                if (fetch.FromNotModifiedCache)
                {
                    StateChanged?.Invoke();
                    return GetStatusSnapshot();
                }

                latestManifest = fetch.Manifest;
                var v = fetch.Validation!;
                if (v.IsValid)
                {
                    currentState = currentState with
                    {
                        State = SelfUpdateOperationState.Available,
                        TargetVersion = fetch.Manifest!.Version,
                        SignatureStatus = v.SignatureResult.Status,
                        PhaseMessage = v.Summary,
                        LastError = null,
                        Manifest = fetch.Manifest,
                        RequiresServerStop = fetch.Manifest.RequiresServerStop
                    };
                }
                else
                {
                    currentState = currentState with
                    {
                        State = v.BlockedByQuarantine ? SelfUpdateOperationState.Quarantined : SelfUpdateOperationState.Idle,
                        TargetVersion = fetch.Manifest?.Version,
                        SignatureStatus = v.SignatureResult.Status,
                        PhaseMessage = v.Summary,
                        LastError = v.SignatureResult.Status == SignatureStatus.Valid ? null : v.Summary,
                        Manifest = v.SignatureResult.Status == SignatureStatus.Valid ? fetch.Manifest : null
                    };
                }

                await stateStore.SaveAsync(currentState, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                currentSettings = await settingsStore.UpdateCheckMetadataAsync(now, nextCheck, null, token).ConfigureAwait(false);
                currentState = currentState with
                {
                    State = SelfUpdateOperationState.Failed,
                    PhaseMessage = $"Falha ao consultar atualizações: {ex.Message}",
                    LastError = ex.Message
                };
                await stateStore.SaveAsync(currentState, token).ConfigureAwait(false);
            }

            StateChanged?.Invoke();
            return GetStatusSnapshot();
        }
        finally
        {
            checkGate.Release();
        }
    }

    public async Task<SelfUpdateStatusDto> SaveSettingsAsync(SelfUpdateSettingsDto updated, CancellationToken token = default)
    {
        currentSettings = await settingsStore.SaveAsync(updated, keyRing.IsProductionChannelConfigured, token).ConfigureAwait(false);
        StateChanged?.Invoke();
        return GetStatusSnapshot();
    }

    public async Task<SelfUpdateStatusDto> DownloadPreparedAsync(CancellationToken token = default)
    {
        if (latestManifest is null)
            throw new InvalidOperationException("Verifique primeiro se existe uma atualização disponível.");

        downloadCts?.Cancel();
        downloadCts?.Dispose();
        downloadCts = CancellationTokenSource.CreateLinkedTokenSource(token);

        var preparer = new SelfUpdatePackagePreparer(http);
        string installed = GetInstalledVersion();
        currentState = currentState with
        {
            State = SelfUpdateOperationState.Downloading,
            TargetVersion = latestManifest.Version,
            PhaseMessage = $"A descarregar {latestManifest.Version}…"
        };
        await stateStore.SaveAsync(currentState, token).ConfigureAwait(false);
        StateChanged?.Invoke();

        try
        {
            var plan = await preparer.PrepareAsync(
                latestManifest,
                installed,
                installDirectory,
                profileDirectory,
                currentSettings.Channel,
                keyRing,
                currentSettings.QuarantinedVersions,
                allowLoopbackTestChannel,
                isAutomaticInstall: false,
                token: downloadCts.Token).ConfigureAwait(false);

            currentState = currentState with
            {
                ActiveRunId = plan.RunId,
                State = SelfUpdateOperationState.Prepared,
                StagingDirectory = plan.StagingDirectory,
                ExtractedPackageDirectory = plan.ExtractedDirectory,
                PhaseMessage = $"Pacote {latestManifest.Version} validado e pronto a aplicar.",
                LastError = null,
                Manifest = latestManifest
            };
            await stateStore.SaveAsync(currentState, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            currentState = currentState with
            {
                State = SelfUpdateOperationState.Available,
                PhaseMessage = "Transferência cancelada com segurança.",
                LastError = null
            };
            await stateStore.SaveAsync(currentState, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            currentState = currentState with
            {
                State = SelfUpdateOperationState.Failed,
                PhaseMessage = $"Erro ao preparar pacote: {ex.Message}",
                LastError = ex.Message
            };
            await stateStore.SaveAsync(currentState, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            StateChanged?.Invoke();
        }

        return GetStatusSnapshot();
    }

    public async Task<GenericActionResponse> RequestApplyOrRollbackAsync(string action, string? testKeyFile = null, CancellationToken token = default)
    {
        if (hasBlockingMaintenance is not null && await hasBlockingMaintenance(token).ConfigureAwait(false))
            throw new InvalidOperationException("Existe outra operação de manutenção crítica ativa; aguarde a conclusão antes de atualizar o gestor.");

        if (action.Equals("Rollback", StringComparison.OrdinalIgnoreCase))
        {
            launchUpdaterProcess?.Invoke("rollback", BuildCommonArgs(testKeyFile));
            return new GenericActionResponse(true, "Rollback do gestor iniciado através de CS2Servers.Updater.");
        }

        if (latestManifest is null && currentState.Manifest is null)
            throw new InvalidOperationException("Nenhum manifesto autenticado disponível para aplicar.");

        var manifest = latestManifest ?? currentState.Manifest!;
        string? url = currentSettings.ConfiguredChannelUrl ?? manifest.PackageUrl;
        var extra = BuildCommonArgs(testKeyFile).ToList();
        if (!string.IsNullOrWhiteSpace(currentSettings.ConfiguredChannelUrl))
        {
            extra.Add("--manifest-url");
            extra.Add(currentSettings.ConfiguredChannelUrl!);
        }

        launchUpdaterProcess?.Invoke("apply", extra);
        return new GenericActionResponse(true, $"Atualização do gestor para {manifest.Version} entregue ao processo CS2Servers.Updater.");
    }

    public async Task<SelfUpdateStatusDto> CancelPendingAsync(CancellationToken token = default)
    {
        downloadCts?.Cancel();
        if (currentState.State is SelfUpdateOperationState.Downloading or SelfUpdateOperationState.Verifying or SelfUpdateOperationState.Prepared or SelfUpdateOperationState.Available)
        {
            currentState = SelfUpdateStateRecord.CreateIdle(GetInstalledVersion(), installDirectory, timeProvider.GetUtcNow());
            await stateStore.SaveAsync(currentState, token).ConfigureAwait(false);
            StateChanged?.Invoke();
        }
        return GetStatusSnapshot();
    }

    public async Task<SelfUpdateStatusDto> ClearQuarantineAsync(string? version, CancellationToken token = default)
    {
        currentSettings = await settingsStore.ClearQuarantineAsync(version, token).ConfigureAwait(false);
        StateChanged?.Invoke();
        return GetStatusSnapshot();
    }

    public SelfUpdateStatusDto GetStatusSnapshot()
    {
        string installed = GetInstalledVersion();
        var marker = SelfUpdateStateStore.TryReadInstallVersion(installDirectory);
        bool canRollback = marker is not null &&
            !string.IsNullOrWhiteSpace(marker.BackupDirectory) &&
            Directory.Exists(marker.BackupDirectory);

        return new SelfUpdateStatusDto(
            installed,
            installDirectory,
            latestManifest?.Version ?? currentState.TargetVersion,
            currentSettings.Channel,
            string.IsNullOrWhiteSpace(currentSettings.ConfiguredChannelUrl)
                ? "Canal oficial de produção não configurado"
                : currentSettings.ConfiguredChannelUrl,
            keyRing.IsProductionChannelConfigured,
            currentSettings.Policy,
            currentSettings.CheckIntervalHours,
            currentState.SignatureStatus,
            currentState.State,
            currentState.PhaseMessage,
            latestManifest?.ReleaseNotes ?? currentState.Manifest?.ReleaseNotes,
            latestManifest?.RequiresServerStop ?? currentState.RequiresServerStop,
            currentSettings.LastCheckUtc,
            currentSettings.NextCheckUtc,
            currentState.LastError,
            currentSettings.QuarantinedVersions,
            canRollback,
            canRollback ? marker!.PreviousVersion : null,
            currentSettings.History,
            latestManifest ?? currentState.Manifest);
    }

    private string GetInstalledVersion() =>
        SelfUpdateStateStore.TryReadInstallVersion(installDirectory)?.Version ?? AppMetadata.Version;

    private IReadOnlyList<string> BuildCommonArgs(string? testKeyFile)
    {
        var args = new List<string> { "--data-dir", profileDirectory, "--install-dir", installDirectory };
        if (!string.IsNullOrWhiteSpace(testKeyFile))
        {
            args.Add("--test-key-file");
            args.Add(testKeyFile);
        }
        if (allowLoopbackTestChannel)
            args.Add("--allow-loopback");
        return args;
    }

    private void DefaultLaunchUpdater(string verb, IReadOnlyList<string>? extraArgs)
    {
        string updaterExe = Path.Combine(installDirectory, "CS2Servers.Updater.exe");
        if (!File.Exists(updaterExe))
            throw new FileNotFoundException("CS2Servers.Updater.exe não encontrado na instalação atual.", updaterExe);

        var psi = new ProcessStartInfo
        {
            FileName = updaterExe,
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add(verb);
        if (extraArgs is not null)
        {
            foreach (string a in extraArgs)
                psi.ArgumentList.Add(a);
        }
        Process.Start(psi);
    }

    public ValueTask DisposeAsync()
    {
        if (disposed) return ValueTask.CompletedTask;
        disposed = true;
        downloadCts?.Cancel();
        downloadCts?.Dispose();
        checkGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
