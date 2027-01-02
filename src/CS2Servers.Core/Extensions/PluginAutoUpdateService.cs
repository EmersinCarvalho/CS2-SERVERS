using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Extensions;

public sealed class PluginAutoUpdateService : IAsyncDisposable
{
    public const long MinimumFreeBytesForUpdate = 100L * 1024 * 1024;

    private readonly Func<Installation?> resolveInstallation;
    private readonly Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles;
    private readonly InstanceLifecycleManager lifecycle;
    private readonly AutoRecoveryCoordinator autoRecovery;
    private readonly RconService? rconService;
    private readonly FrameworkManagerService frameworkService;
    private readonly PluginManagerService pluginService;
    private readonly PluginUpdateStore store;
    private readonly BackupService? backupService;
    private readonly Func<long>? freeSpaceProvider;
    private readonly TimeProvider timeProvider;
    private readonly MaintenanceOrchestratorService? orchestrator;
    private readonly Func<bool>? isAutomationPaused;
    private readonly Func<CS2Servers.Contracts.AutonomousOperationProfile>? getOperationProfile;

    private readonly SemaphoreSlim stateGate = new(1, 1);
    private readonly SemaphoreSlim executionGate = new(1, 1);
    private readonly CancellationTokenSource lifetimeCts = new();

    private PluginUpdateStoreDocument currentDoc = new(PluginUpdateStore.CurrentSchemaVersion, new PluginAutoUpdateSettings(), [], [], []);
    private bool initialized;
    private bool disposed;

    public TimeSpan PostUpdateValidationTimeout { get; set; } = TimeSpan.FromSeconds(25);
    public TimeSpan PostUpdateValidationPollInterval { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan PostStartReadyTimeout { get; set; } = TimeSpan.FromSeconds(90);

    public event Action? StateChanged;

    public PluginAutoUpdateService(
        Func<Installation?> resolveInstallation,
        Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles,
        InstanceLifecycleManager lifecycle,
        AutoRecoveryCoordinator autoRecovery,
        RconService? rconService,
        FrameworkManagerService frameworkService,
        PluginManagerService pluginService,
        PluginUpdateStore? store = null,
        BackupService? backupService = null,
        Func<long>? freeSpaceProvider = null,
        TimeProvider? timeProvider = null,
        MaintenanceOrchestratorService? orchestrator = null,
        Func<bool>? isAutomationPaused = null,
        Func<CS2Servers.Contracts.AutonomousOperationProfile>? getOperationProfile = null)
    {
        this.resolveInstallation = resolveInstallation;
        this.resolveProfiles = resolveProfiles;
        this.lifecycle = lifecycle;
        this.autoRecovery = autoRecovery;
        this.rconService = rconService;
        this.frameworkService = frameworkService;
        this.pluginService = pluginService;
        this.store = store ?? new PluginUpdateStore();
        this.backupService = backupService;
        this.freeSpaceProvider = freeSpaceProvider;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.orchestrator = orchestrator;
        this.isAutomationPaused = isAutomationPaused;
        this.getOperationProfile = getOperationProfile;
    }

    public PluginUpdateStoreDocument GetSnapshot() => currentDoc;

    /// <summary>
    /// Reads plugin-updates.json from disk without writing or changing initialized state,
    /// allowing the Desktop UI in Worker mode to display live queue/quarantine/history state.
    /// </summary>
    public async Task ReloadSnapshotFromDiskAsync(CancellationToken token = default)
    {
        if (disposed) return;
        var installation = resolveInstallation();
        if (installation is null) return;
        try
        {
            var loaded = await store.LoadAsync(installation.Root, token).ConfigureAwait(false);
            currentDoc = loaded;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Keep last valid in-memory snapshot if file is momentarily locked or unreadable.
        }
    }

    public async Task InitializeAndRecoverAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var installation = resolveInstallation();
        if (installation is null)
            return;

        await executionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await store.LoadAsync(installation.Root, token).ConfigureAwait(false);
            var now = timeProvider.GetUtcNow();
            bool changed = false;

            var queue = doc.Queue.ToList();
            var quarantine = doc.Quarantine.ToList();
            var history = doc.History.ToList();

            for (int i = 0; i < queue.Count; i++)
            {
                var item = queue[i];
                if (!item.State.IsInProgress())
                    continue;

                changed = true;
                CleanupDirectoryQuietly(item.StagingDirectory);

                if (item.State is PluginUpdateQueueState.Updating or PluginUpdateQueueState.ValidatingLoad or PluginUpdateQueueState.Restoring &&
                    !string.IsNullOrWhiteSpace(item.SnapshotDirectory) &&
                    Directory.Exists(item.SnapshotDirectory))
                {
                    // Mid-apply crash recovery: restore snapshot safely and never assume completion
                    try
                    {
                        await RestoreFilesAndMetadataAsync(installation, item).ConfigureAwait(false);
                        queue[i] = item with
                        {
                            State = PluginUpdateQueueState.Restored,
                            LastError = "Atualização interrompida a meio; snapshot anterior restaurado automaticamente ao reabrir.",
                            StagingDirectory = null
                        };
                        history.Add(new PluginUpdateHistoryEntry(
                            Guid.NewGuid().ToString("N")[..12],
                            item.PluginId,
                            item.PluginName,
                            item.CurrentVersion,
                            item.TargetVersion,
                            now,
                            item.Origin,
                            item.ExpectedSha256,
                            item.PreviouslyActiveInstanceIds ?? [],
                            TimeSpan.Zero,
                            "Restaurada após interrupção",
                            item.SnapshotDirectory,
                            true,
                            "Snapshot restaurado na recuperação de arranque.",
                            "Aplicação interrompida antes da conclusão.",
                            Scope: item.Scope,
                            TargetInstanceId: item.TargetInstanceId,
                            ScopeLabel: item.ScopeLabel));
                    }
                    catch (Exception ex)
                    {
                        queue[i] = item with
                        {
                            State = PluginUpdateQueueState.Failed,
                            LastError = $"Interrupção crítica e falha no restauro: {ex.Message}",
                            StagingDirectory = null
                        };
                        doc = doc with { Settings = doc.Settings with { PriorityAlert = $"Falha ao recuperar '{item.PluginName}': {ex.Message}" } };
                    }
                }
                else
                {
                    // Pre-apply download/validation/backup crash: clean state and allow safe retry
                    queue[i] = item with
                    {
                        State = PluginUpdateQueueState.Available,
                        LastError = "Preparação interrompida antes da escrita em disco; pronta para nova tentativa.",
                        StagingDirectory = null
                    };
                }
            }

            // Clean stale staging folders left by unexpected process exit
            CleanupStaleStagingFolders(installation.Root);

            var settings = doc.Settings;
            if (settings.NextCheckUtc is null)
            {
                settings = settings with { NextCheckUtc = now.AddMinutes(settings.CheckIntervalMinutes) };
                changed = true;
            }

            currentDoc = new PluginUpdateStoreDocument(PluginUpdateStore.CurrentSchemaVersion, settings, queue, quarantine, history);
            if (changed)
                await SaveCurrentLockedAsync(installation.Root, token).ConfigureAwait(false);

            initialized = true;
        }
        finally
        {
            executionGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task OnSchedulerTickAsync(CancellationToken token = default)
    {
        if (disposed || !initialized) return;
        if (isAutomationPaused?.Invoke() == true) return;
        var profile = getOperationProfile?.Invoke() ?? CS2Servers.Contracts.AutonomousOperationProfile.Custom;
        if (profile == CS2Servers.Contracts.AutonomousOperationProfile.Manual) return;

        var installation = resolveInstallation();
        if (installation is null) return;

        var (safeBase, safety) = BasePathSafetyValidator.ValidateForAutomaticWrite(installation.Root);
        if (!safeBase)
        {
            if (currentDoc.Settings.PriorityAlert != safety.Message)
            {
                currentDoc = currentDoc with { Settings = currentDoc.Settings with { PriorityAlert = safety.Message } };
                StateChanged?.Invoke();
            }
            return;
        }

        var now = timeProvider.GetUtcNow();
        var nextCheck = currentDoc.Settings.NextCheckUtc;
        if (nextCheck is null || now >= nextCheck.Value)
        {
            await CheckAllPluginsAsync(isScheduled: true, token).ConfigureAwait(false);
        }

        if (profile == CS2Servers.Contracts.AutonomousOperationProfile.Assisted)
            return; // Semiautomático prepares updates without auto-installing

        await ProcessAutomaticQueueAsync(token).ConfigureAwait(false);
    }

    public async Task UpdateSettingsAsync(
        int checkIntervalMinutes,
        bool onlyUpdateWhenEmptyOrStopped,
        CancellationToken token = default)
    {
        var installation = resolveInstallation()
            ?? throw new InvalidOperationException("Base CS2 V2 não configurada.");

        int norm = PluginAutoUpdateSettings.NormalizeInterval(checkIntervalMinutes);
        var now = timeProvider.GetUtcNow();

        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var next = (currentDoc.Settings.LastCheckUtc ?? now).AddMinutes(norm);
            if (next < now) next = now.AddMinutes(norm);
            currentDoc = currentDoc with
            {
                Settings = currentDoc.Settings with
                {
                    CheckIntervalMinutes = norm,
                    OnlyUpdateWhenEmptyOrStopped = onlyUpdateWhenEmptyOrStopped,
                    NextCheckUtc = next
                }
            };
            await store.SaveAsync(installation.Root, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task<IReadOnlyList<InstalledPluginInfo>> CheckAllPluginsAsync(
        bool isScheduled = false,
        CancellationToken token = default)
    {
        var installation = resolveInstallation();
        if (installation is null) return [];

        await executionGate.WaitAsync(token).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        try
        {
            if (!initialized)
                currentDoc = await store.LoadAsync(installation.Root, token).ConfigureAwait(false);

            var frameworks = await frameworkService.InspectAsync(installation, token: token).ConfigureAwait(false);
            var plugins = await pluginService.ScanPluginsAsync(installation, frameworks, token: token).ConfigureAwait(false);

            int checkedCount = 0;
            int foundCount = 0;
            int errorCount = 0;

            var queue = currentDoc.Queue.ToList();
            var quarantine = currentDoc.Quarantine.ToList();

            foreach (var p in plugins)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(p.GitHubRepository))
                    continue;

                checkedCount++;
                try
                {
                    var refreshed = await pluginService.CheckPluginUpdateAsync(installation, p, frameworks, token).ConfigureAwait(false);
                    if (refreshed.UpdatePolicy == PluginUpdatePolicy.Pinned)
                        continue;

                    if (string.IsNullOrWhiteSpace(refreshed.LatestAvailableVersion) ||
                        !PluginSourceResolver.TryCompareVersionsSafely(refreshed.LatestAvailableVersion, refreshed.DisplayVersion, out int cmp) ||
                        cmp <= 0)
                    {
                        continue;
                    }

                    var inspection = await pluginService.InspectSourceAsync(refreshed.GitHubRepository!, refreshed.IncludePrereleases, token).ConfigureAwait(false);
                    if (!inspection.IsCompatible || inspection.SelectedRelease is null || inspection.SelectedAsset is null)
                        continue;

                    foundCount++;
                    string targetVer = inspection.SelectedRelease.NormalizedVersion;
                    bool quarantined = quarantine.Any(q =>
                        q.PluginId.Equals(refreshed.Id, StringComparison.OrdinalIgnoreCase) &&
                        PluginSourceResolver.CompareVersions(q.Version, targetVer) == 0 &&
                        !q.ManuallyReauthorized);

                    var existingIdx = queue.FindIndex(q =>
                        q.PluginId.Equals(refreshed.Id, StringComparison.OrdinalIgnoreCase) &&
                        PluginSourceResolver.CompareVersions(q.TargetVersion, targetVer) == 0 &&
                        !q.State.IsTerminal());

                    var desiredState = quarantined
                        ? PluginUpdateQueueState.Quarantined
                        : PluginUpdateQueueState.Available;

                    if (existingIdx >= 0)
                    {
                        // Deduplicate: keep existing queue entry without duplicating
                        if (quarantined && queue[existingIdx].State != PluginUpdateQueueState.Quarantined)
                            queue[existingIdx] = queue[existingIdx] with { State = PluginUpdateQueueState.Quarantined };
                    }
                    else
                    {
                        queue.Add(new PluginUpdateQueueItem(
                            Guid.NewGuid().ToString("N")[..12],
                            refreshed.Id,
                            refreshed.Name,
                            refreshed.GitHubRepository!,
                            refreshed.DisplayVersion,
                            targetVer,
                            inspection.SelectedAsset.Name,
                            inspection.SelectedAsset.DownloadUrl,
                            inspection.SelectedAsset.Sha256Digest,
                            refreshed.UpdatePolicy,
                            desiredState,
                            now,
                            0,
                            quarantined ? "Versão anteriormente em quarentena." : null,
                            null,
                            installation.BaseDirectory,
                            PreviouslyEnabled: refreshed.IsEnabled,
                            Origin: isScheduled ? PluginUpdateOrigin.Automatic : PluginUpdateOrigin.Manual,
                            Scope: refreshed.Scope,
                            TargetInstanceId: refreshed.TargetInstanceId,
                            ScopeLabel: refreshed.ScopeDisplayLabel));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // Transient API / network errors do not quarantine versions
                    errorCount++;
                }
            }

            string summary = $"{(isScheduled ? "Automática" : "Manual")}: {checkedCount} verificado(s), {foundCount} atualização(ões), {errorCount} erro(s) de rede/API.";
            var next = now.AddMinutes(currentDoc.Settings.CheckIntervalMinutes);
            currentDoc = currentDoc with
            {
                Settings = currentDoc.Settings with
                {
                    LastCheckUtc = now,
                    NextCheckUtc = next,
                    LastCheckSummary = summary
                },
                Queue = TrimQueue(queue)
            };
            await SaveCurrentLockedAsync(installation.Root, token).ConfigureAwait(false);
        }
        finally
        {
            executionGate.Release();
        }

        StateChanged?.Invoke();
        return await GetAnnotatedPluginsAsync(token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<InstalledPluginInfo>> GetAnnotatedPluginsAsync(CancellationToken token = default)
    {
        var installation = resolveInstallation();
        if (installation is null) return [];
        var frameworks = await frameworkService.InspectAsync(installation, token: token).ConfigureAwait(false);
        var plugins = await pluginService.ScanPluginsAsync(installation, frameworks, token: token).ConfigureAwait(false);
        return AnnotatePlugins(plugins);
    }

    public IReadOnlyList<InstalledPluginInfo> AnnotatePlugins(IReadOnlyList<InstalledPluginInfo> plugins)
    {
        var queue = currentDoc.Queue;
        var quarantine = currentDoc.Quarantine;

        return plugins.Select(p =>
        {
            var activeQ = queue.LastOrDefault(q =>
                q.PluginId.Equals(p.Id, StringComparison.OrdinalIgnoreCase) &&
                !q.State.IsTerminal() &&
                (q.State is PluginUpdateQueueState.Downloading or PluginUpdateQueueState.Validating or PluginUpdateQueueState.CreatingBackup or PluginUpdateQueueState.Updating or PluginUpdateQueueState.ValidatingLoad or PluginUpdateQueueState.Restoring ||
                 (PluginSourceResolver.TryCompareVersionsSafely(q.TargetVersion, p.DisplayVersion, out int qCmp) && qCmp > 0)));
            var quar = quarantine.LastOrDefault(q =>
                q.PluginId.Equals(p.Id, StringComparison.OrdinalIgnoreCase) &&
                !q.ManuallyReauthorized &&
                !string.IsNullOrWhiteSpace(p.LatestAvailableVersion) &&
                PluginSourceResolver.CompareVersions(q.Version, p.LatestAvailableVersion) == 0);

            if (activeQ is null && quar is null) return p;

            bool awaitingMaint = activeQ?.State == PluginUpdateQueueState.AwaitingMaintenance;
            string? detail = activeQ?.DeferReason ?? activeQ?.LastError;

            return p with
            {
                AwaitingMaintenance = p.AwaitingMaintenance || awaitingMaint,
                ActiveQueueState = activeQ?.State,
                QueueStatusDetail = detail,
                IsQuarantined = quar is not null,
                QuarantineReason = quar?.Reason
            };
        }).ToArray();
    }

    public async Task<PluginUpdateQueueItem> EnqueueUpdateAsync(
        InstalledPluginInfo plugin,
        PluginInspectionResult inspection,
        PluginUpdateOrigin origin,
        CancellationToken token = default)
    {
        var installation = resolveInstallation()
            ?? throw new InvalidOperationException("Base CS2 V2 não configurada.");
        if (!inspection.IsCompatible || inspection.SelectedRelease is null || inspection.SelectedAsset is null)
            throw new InvalidDataException(inspection.CompatibilityReason);

        string targetVer = inspection.SelectedRelease.NormalizedVersion;
        if (!PluginSourceResolver.TryCompareVersionsSafely(targetVer, plugin.DisplayVersion, out int cmp) || cmp <= 0)
            throw new InvalidOperationException($"A versão '{targetVer}' não é superior à instalada ('{plugin.DisplayVersion}').");

        await executionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            var existing = queue.FirstOrDefault(q =>
                q.PluginId.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase) &&
                PluginSourceResolver.CompareVersions(q.TargetVersion, targetVer) == 0 &&
                !q.State.IsTerminal());

            if (existing is not null)
                return existing;

            var item = new PluginUpdateQueueItem(
                Guid.NewGuid().ToString("N")[..12],
                plugin.Id,
                plugin.Name,
                plugin.GitHubRepository ?? inspection.Source.GitHubRepository ?? "",
                plugin.DisplayVersion,
                targetVer,
                inspection.SelectedAsset.Name,
                inspection.SelectedAsset.DownloadUrl,
                inspection.SelectedAsset.Sha256Digest,
                plugin.UpdatePolicy,
                PluginUpdateQueueState.Available,
                timeProvider.GetUtcNow(),
                0,
                null,
                null,
                installation.BaseDirectory,
                PreviouslyEnabled: plugin.IsEnabled,
                Origin: origin,
                Scope: plugin.Scope,
                TargetInstanceId: plugin.TargetInstanceId,
                ScopeLabel: plugin.ScopeDisplayLabel);

            queue.Add(item);
            currentDoc = currentDoc with { Queue = TrimQueue(queue) };
            await SaveCurrentLockedAsync(installation.Root, token).ConfigureAwait(false);
            StateChanged?.Invoke();
            return item;
        }
        finally
        {
            executionGate.Release();
        }
    }

    public async Task ProcessAutomaticQueueAsync(CancellationToken token = default)
    {
        if (disposed) return;
        var inst = resolveInstallation();
        if (inst is null) return;
        var (safeBase, safety) = BasePathSafetyValidator.ValidateForAutomaticWrite(inst.Root);
        if (!safeBase)
        {
            currentDoc = currentDoc with { Settings = currentDoc.Settings with { PriorityAlert = safety.Message } };
            StateChanged?.Invoke();
            return;
        }
        var now = timeProvider.GetUtcNow();
        var plugins = await GetAnnotatedPluginsAsync(token).ConfigureAwait(false);
        var autoPolicyMap = plugins.ToDictionary(p => p.Id, p => p, StringComparer.OrdinalIgnoreCase);

        var eligibleIds = currentDoc.Queue
            .Where(q =>
                q.State is PluginUpdateQueueState.Available or PluginUpdateQueueState.AwaitingMaintenance or PluginUpdateQueueState.Failed &&
                (q.NextAttemptUtc is null || now >= q.NextAttemptUtc.Value) &&
                autoPolicyMap.TryGetValue(q.PluginId, out var p) &&
                p.UpdatePolicy == PluginUpdatePolicy.Automatic &&
                !currentDoc.Quarantine.Any(qr => qr.PluginId.Equals(q.PluginId, StringComparison.OrdinalIgnoreCase) &&
                                                  PluginSourceResolver.CompareVersions(qr.Version, q.TargetVersion) == 0 &&
                                                  !qr.ManuallyReauthorized))
            .Select(q => q.Id)
            .ToArray();

        if (eligibleIds.Length > 0)
            await ApplyBatchAsync(eligibleIds, forceManualApply: false, token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PluginUpdateHistoryEntry>> ApplyBatchAsync(
        IReadOnlyList<string> queueItemIds,
        bool forceManualApply,
        CancellationToken token = default)
    {
        var installation = resolveInstallation();
        if (installation is null || queueItemIds.Count == 0) return [];

        await executionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var frameworks = await frameworkService.InspectAsync(installation, token: token).ConfigureAwait(false);
            var plugins = await pluginService.ScanPluginsAsync(installation, frameworks, token: token).ConfigureAwait(false);

            // Step 1: Safe preparation for every requested item BEFORE acquiring maintenance or stopping servers
            var prepared = new List<(PluginUpdateQueueItem Item, byte[] ZipBytes, string Sha256, ValidatedPluginPayload Payload, InstalledPluginInfo Plugin)>();
            var results = new List<PluginUpdateHistoryEntry>();

            foreach (string qid in queueItemIds.Distinct(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var item = currentDoc.Queue.FirstOrDefault(q => q.Id == qid);
                if (item is null || item.State is PluginUpdateQueueState.Completed or PluginUpdateQueueState.Restored or PluginUpdateQueueState.Quarantined or PluginUpdateQueueState.Cancelled)
                    continue;

                var plugin = plugins.FirstOrDefault(p => p.Id.Equals(item.PluginId, StringComparison.OrdinalIgnoreCase));
                if (plugin is null)
                {
                    await UpdateQueueItemAsync(installation.Root, item with { State = PluginUpdateQueueState.Cancelled, LastError = "Plugin removido da base." }, token).ConfigureAwait(false);
                    continue;
                }

                if (!forceManualApply && plugin.UpdatePolicy == PluginUpdatePolicy.Pinned)
                {
                    await UpdateQueueItemAsync(installation.Root, item with { State = PluginUpdateQueueState.Cancelled, LastError = "Plugin com versão fixa." }, token).ConfigureAwait(false);
                    continue;
                }

                if (!forceManualApply && IsQuarantined(item.PluginId, item.TargetVersion))
                {
                    await UpdateQueueItemAsync(installation.Root, item with { State = PluginUpdateQueueState.Quarantined, LastError = "Versão em quarentena." }, token).ConfigureAwait(false);
                    continue;
                }

                var prep = await PreparePackageForItemAsync(installation, item, plugin, frameworks, token).ConfigureAwait(false);
                if (prep is not null)
                    prepared.Add((prep.Value.Item, prep.Value.ZipBytes, prep.Value.Sha256, prep.Value.Payload, plugin));
            }

            if (prepared.Count == 0)
                return results;

            // Step 2: Group prepared items by maintenance scope so PerInstance(A) NEVER stops or affects B
            var scopeGroups = prepared
                .GroupBy(p => p.Plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(p.Plugin.TargetInstanceId)
                    ? $"inst:{InstancePluginRuntimeMaterializer.SanitizeInstanceId(p.Plugin.TargetInstanceId).ToLowerInvariant()}"
                    : "__shared__", StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var allProfilesOnBase = resolveProfiles()
                .Where(p => Path.GetFullPath(installation.BaseDirectory).Equals(Path.GetFullPath(resolveInstallation()?.BaseDirectory ?? ""), StringComparison.OrdinalIgnoreCase))
                .ToArray();

            foreach (var group in scopeGroups)
            {
                var groupList = group.ToList();
                bool isInstanceScoped = group.Key.StartsWith("inst:", StringComparison.OrdinalIgnoreCase);
                string? groupInstId = isInstanceScoped ? groupList[0].Plugin.TargetInstanceId : null;
                var groupProfiles = isInstanceScoped && !string.IsNullOrWhiteSpace(groupInstId)
                    ? allProfilesOnBase.Where(p => string.Equals(p.Instance.Id, groupInstId, StringComparison.OrdinalIgnoreCase)).ToArray()
                    : allProfilesOnBase;
                string groupLabel = isInstanceScoped ? $"Instância: {groupInstId}" : "Global/Partilhado";

                if (orchestrator is not null)
                {
                    string pluginTitles = string.Join(", ", groupList.Select(p => $"{p.Plugin.Name} v{p.Item.TargetVersion}"));
                    bool forceAuth = forceManualApply || !currentDoc.Settings.OnlyUpdateWhenEmptyOrStopped;
                    bool insideOuterBatch = MaintenanceAmbientScope.Active is not null;

                    try
                    {
                        var batchRes = await orchestrator.ExecuteCoordinatedActionAsync(
                            new MaintenanceOperationRequest(
                                MaintenanceOperationKind.PluginUpdate,
                                groupList.All(p => p.Item.Origin == PluginUpdateOrigin.Manual)
                                    ? MaintenanceOperationOrigin.Manual
                                    : MaintenanceOperationOrigin.Automatic,
                                $"Atualizar plugins [{groupLabel}] ({pluginTitles})",
                                installation.BaseDirectory,
                                groupProfiles.Select(p => p.Instance.Id).ToArray(),
                                DeduplicationKey: $"plugin-batch:{group.Key}:" + string.Join("|", groupList.Select(p => $"{p.Item.PluginId}@{p.Item.TargetVersion}").OrderBy(x => x, StringComparer.Ordinal)),
                                ForceAuthorization: forceAuth,
                                AllowNestedWithinActiveLease: insideOuterBatch,
                                IsInstanceScopedOnly: isInstanceScoped),
                            async (_, ctx, ct) => await ApplyPreparedBatchUnderOrchestratorAsync(installation, groupList, groupProfiles, ctx, insideOuterBatch, ct).ConfigureAwait(false),
                            token).ConfigureAwait(false);
                        results.AddRange(batchRes);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException)
                    {
                        foreach (var p in groupList)
                        {
                            CleanupDirectoryQuietly(p.Item.StagingDirectory);
                            await UpdateQueueItemAsync(installation.Root, p.Item with
                            {
                                State = PluginUpdateQueueState.AwaitingMaintenance,
                                DeferReason = ex.Message,
                                StagingDirectory = null
                            }, CancellationToken.None).ConfigureAwait(false);
                        }
                        StateChanged?.Invoke();
                    }
                    continue;
                }

                // Standalone coordination path (when no external MaintenanceOrchestratorService is attached)
                var conflict = groupProfiles.FirstOrDefault(p => lifecycle.GetSnapshot(p.Instance.Id).State == InstanceLifecycleState.ExternalConflict);
                if (conflict is not null)
                {
                    string reason = $"Conflito de processo externo na instância '{conflict.Instance.Id}'.";
                    foreach (var p in groupList)
                    {
                        CleanupDirectoryQuietly(p.Item.StagingDirectory);
                        await UpdateQueueItemAsync(installation.Root, p.Item with
                        {
                            State = PluginUpdateQueueState.AwaitingMaintenance,
                            DeferReason = reason,
                            StagingDirectory = null
                        }, token).ConfigureAwait(false);
                    }
                    StateChanged?.Invoke();
                    continue;
                }

                var activeProfiles = groupProfiles
                    .Where(p => lifecycle.GetSnapshot(p.Instance.Id).State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.StartRequested or InstanceLifecycleState.Stopping)
                    .ToArray();

                if (!forceManualApply && currentDoc.Settings.OnlyUpdateWhenEmptyOrStopped && activeProfiles.Length > 0)
                {
                    string? deferReason = await CheckSafeMaintenanceWindowAsync(activeProfiles, token).ConfigureAwait(false);
                    if (deferReason is not null)
                    {
                        foreach (var p in groupList)
                        {
                            CleanupDirectoryQuietly(p.Item.StagingDirectory);
                            await UpdateQueueItemAsync(installation.Root, p.Item with
                            {
                                State = PluginUpdateQueueState.AwaitingMaintenance,
                                DeferReason = deferReason,
                                StagingDirectory = null
                            }, token).ConfigureAwait(false);
                        }
                        StateChanged?.Invoke();
                        continue;
                    }
                }

                // Step 3: Stop ONLY affected active instances FIRST (releasing runtime leases), then acquire scoped maintenance lock
                var previouslyActive = new List<InstanceLaunchProfile>();
                foreach (var prof in activeProfiles)
                {
                    token.ThrowIfCancellationRequested();
                    autoRecovery.MarkIntentionalStop(prof.Instance.Id);
                    await lifecycle.StopAsync(prof.Instance.Id, token).ConfigureAwait(false);
                    previouslyActive.Add(prof);
                }
                string[] activeIds = previouslyActive.Select(p => p.Instance.Id).ToArray();

                FileStream? maintenance;
                try
                {
                    maintenance = isInstanceScoped && !string.IsNullOrWhiteSpace(groupInstId)
                        ? installation.AcquireInstanceMaintenance(groupInstId)
                        : installation.AcquireMaintenance();
                }
                catch (IOException)
                {
                    foreach (var p in groupList)
                    {
                        CleanupDirectoryQuietly(p.Item.StagingDirectory);
                        await UpdateQueueItemAsync(installation.Root, p.Item with
                        {
                            State = PluginUpdateQueueState.AwaitingMaintenance,
                            DeferReason = isInstanceScoped ? $"Instância '{groupInstId}' em manutenção por outra operação." : "Base CS2 em manutenção por outra operação.",
                            StagingDirectory = null
                        }, CancellationToken.None).ConfigureAwait(false);
                    }
                    await RestartProfilesAsync(previouslyActive).ConfigureAwait(false);
                    StateChanged?.Invoke();
                    continue;
                }

                // Step 4: Backup/Verify Snapshot + Apply every plugin in this scope group while lock is held
                var appliedItems = new List<(PluginUpdateQueueItem Item, InstalledPluginInfo Plugin, string Sha256, DateTimeOffset StartedUtc)>();
                try
                {
                    if (backupService is not null)
                    {
                        try
                        {
                            await backupService.CreateRecoveryPointAsync($"Pré-atualização de plugins ({groupLabel})", BackupComponents.Extensions, groupInstId, token).ConfigureAwait(false);
                        }
                        catch { }
                    }

                    foreach (var entry in groupList)
                    {
                        var swStart = timeProvider.GetUtcNow();
                        var item = entry.Item;
                        try
                        {
                            string stamp = swStart.ToString("yyyyMMdd-HHmmss");
                            string scopeTag = isInstanceScoped && !string.IsNullOrWhiteSpace(groupInstId)
                                ? $"-{InstancePluginRuntimeMaterializer.SanitizeInstanceId(groupInstId)}"
                                : "";
                            string snapDir = Path.Combine(installation.Root, "extensions-backups", $"{stamp}-upd-{entry.Plugin.Name}{scopeTag}");
                            await UpdateQueueItemAsync(installation.Root, item with
                            {
                                State = PluginUpdateQueueState.CreatingBackup,
                                PreviouslyActiveInstanceIds = activeIds,
                                SnapshotDirectory = snapDir
                            }, CancellationToken.None).ConfigureAwait(false);

                            ArchiveSecurity.CopyDirectorySafely(entry.Plugin.DirectoryPath, snapDir);
                            PluginConfigMerger.VerifyPluginSnapshot(entry.Plugin.DirectoryPath, snapDir, entry.Plugin.Name);
                            item = item with { SnapshotDirectory = snapDir, PreviouslyActiveInstanceIds = activeIds };

                            await UpdateQueueItemAsync(installation.Root, item with { State = PluginUpdateQueueState.Updating }, CancellationToken.None).ConfigureAwait(false);

                            var updatedPlugin = await pluginService.ApplyPreparedZipBytesAsync(
                                installation,
                                entry.ZipBytes,
                                PluginSourceKind.GitHubRelease,
                                $"{item.Repository}@{item.TargetVersion} ({item.AssetName})",
                                item.Repository,
                                $"https://github.com/{item.Repository}",
                                item.TargetVersion,
                                item.TargetVersion,
                                item.AssetName,
                                entry.Plugin.Author,
                                entry.Plugin.Description,
                                entry.Plugin.UpdatePolicy,
                                entry.Plugin.IncludePrereleases,
                                CancellationToken.None,
                                acquireMaintenanceLock: false,
                                scope: entry.Plugin.Scope,
                                targetInstanceId: entry.Plugin.TargetInstanceId).ConfigureAwait(false);

                            if (!entry.Item.PreviouslyEnabled && updatedPlugin.IsEnabled)
                                await pluginService.SetPluginEnabledAsync(installation, updatedPlugin, enable: false, acquireMaintenanceLock: false, CancellationToken.None).ConfigureAwait(false);

                            CleanupDirectoryQuietly(item.StagingDirectory);
                            item = item with { StagingDirectory = null };
                            appliedItems.Add((item, updatedPlugin, entry.Sha256, swStart));
                        }
                        catch (Exception ex)
                        {
                            CleanupDirectoryQuietly(item.StagingDirectory);
                            await RecordFailureAndQuarantineAsync(installation, item, entry.Sha256, activeIds, ex.Message, swStart, rollbackTriggered: false, rollbackResult: null).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    await maintenance.DisposeAsync().ConfigureAwait(false);
                }

                if (appliedItems.Count == 0)
                {
                    await RestartProfilesAsync(previouslyActive).ConfigureAwait(false);
                    StateChanged?.Invoke();
                    continue;
                }

                // Step 5: If no affected servers were active beforehand, mark Completed pending next boot validation
                if (previouslyActive.Count == 0)
                {
                    foreach (var applied in appliedItems)
                    {
                        var nowDone = timeProvider.GetUtcNow();
                        await UpdateQueueItemAsync(installation.Root, applied.Item with
                        {
                            State = PluginUpdateQueueState.Completed,
                            DeferReason = null,
                            LastError = null
                        }, CancellationToken.None).ConfigureAwait(false);

                        var hist = new PluginUpdateHistoryEntry(
                            Guid.NewGuid().ToString("N")[..12],
                            applied.Item.PluginId,
                            applied.Item.PluginName,
                            applied.Item.CurrentVersion,
                            applied.Item.TargetVersion,
                            nowDone,
                            applied.Item.Origin,
                            applied.Sha256,
                            [],
                            nowDone - applied.StartedUtc,
                            $"Instalado [{groupLabel}] (servidores afetados parados; carregamento será validado no próximo arranque)",
                            applied.Item.SnapshotDirectory,
                            false,
                            null,
                            null,
                            applied.Item.Scope,
                            applied.Item.TargetInstanceId,
                            applied.Item.ScopeLabel);
                        await AppendHistoryAsync(installation.Root, hist).ConfigureAwait(false);
                        results.Add(hist);
                    }
                    StateChanged?.Invoke();
                    continue;
                }

                // Step 6: Restart ONLY previously active affected instances and validate RCON load on each
                foreach (var applied in appliedItems)
                    await UpdateQueueItemAsync(installation.Root, applied.Item with { State = PluginUpdateQueueState.ValidatingLoad }, CancellationToken.None).ConfigureAwait(false);

                await RestartProfilesAsync(previouslyActive).ConfigureAwait(false);

                var failedValidation = new List<(PluginUpdateQueueItem Item, string Sha256, DateTimeOffset StartedUtc, string Reason)>();
                var passedValidation = new List<(PluginUpdateQueueItem Item, string Sha256, DateTimeOffset StartedUtc)>();

                var validationResults = await ValidatePluginsLoadedAsync(previouslyActive, appliedItems.Select(a => a.Plugin).ToArray(), token).ConfigureAwait(false);

                foreach (var applied in appliedItems)
                {
                    bool enabled = applied.Item.PreviouslyEnabled;
                    if (!enabled)
                    {
                        passedValidation.Add((applied.Item, applied.Sha256, applied.StartedUtc));
                        continue;
                    }

                    if (validationResults.TryGetValue(applied.Plugin.Name, out var stateInfo) &&
                        stateInfo.State == PluginServerLoadState.ConfirmedLoaded)
                    {
                        passedValidation.Add((applied.Item, applied.Sha256, applied.StartedUtc));
                    }
                    else
                    {
                        string failReason = validationResults.TryGetValue(applied.Plugin.Name, out var info)
                            ? $"Validação pós-atualização falhou ({info.State}: {info.Detail})."
                            : "Timeout ao aguardar confirmação de carregamento (LOADED) via RCON.";
                        failedValidation.Add((applied.Item, applied.Sha256, applied.StartedUtc, failReason));
                    }
                }

                foreach (var pass in passedValidation)
                {
                    var nowDone = timeProvider.GetUtcNow();
                    await UpdateQueueItemAsync(installation.Root, pass.Item with
                    {
                        State = PluginUpdateQueueState.Completed,
                        DeferReason = null,
                        LastError = null
                    }, CancellationToken.None).ConfigureAwait(false);

                    var hist = new PluginUpdateHistoryEntry(
                        Guid.NewGuid().ToString("N")[..12],
                        pass.Item.PluginId,
                        pass.Item.PluginName,
                        pass.Item.CurrentVersion,
                        pass.Item.TargetVersion,
                        nowDone,
                        pass.Item.Origin,
                        pass.Sha256,
                        activeIds,
                        nowDone - pass.StartedUtc,
                        $"Concluída e confirmada via RCON [{groupLabel}]",
                        pass.Item.SnapshotDirectory,
                        false,
                        null,
                        null,
                        pass.Item.Scope,
                        pass.Item.TargetInstanceId,
                        pass.Item.ScopeLabel);
                    await AppendHistoryAsync(installation.Root, hist).ConfigureAwait(false);
                    results.Add(hist);
                }

                // Step 7: Rollback ONLY failed plugins in this scope group, quarantine broken version, and restart affected servers cleanly
                if (failedValidation.Count > 0)
                {
                    foreach (var prof in previouslyActive)
                    {
                        autoRecovery.MarkIntentionalStop(prof.Instance.Id);
                        await lifecycle.StopAsync(prof.Instance.Id, CancellationToken.None).ConfigureAwait(false);
                    }

                    await using (isInstanceScoped && !string.IsNullOrWhiteSpace(groupInstId)
                        ? installation.AcquireInstanceMaintenance(groupInstId)
                        : installation.AcquireMaintenance())
                    {
                        foreach (var fail in failedValidation)
                        {
                            await UpdateQueueItemAsync(installation.Root, fail.Item with { State = PluginUpdateQueueState.Restoring }, CancellationToken.None).ConfigureAwait(false);
                            string rollbackResult;
                            bool rollbackOk = false;
                            try
                            {
                                await RestoreFilesAndMetadataAsync(installation, fail.Item).ConfigureAwait(false);
                                rollbackOk = true;
                                rollbackResult = $"Versão v{fail.Item.CurrentVersion} restaurada com sucesso ({groupLabel}).";
                            }
                            catch (Exception ex)
                            {
                                rollbackResult = $"FALHA NO ROLLBACK: {ex.Message}";
                                await SetPriorityAlertAsync(installation.Root, $"Falha crítica no restauro de '{fail.Item.PluginName}' ({groupLabel}): {ex.Message}").ConfigureAwait(false);
                            }

                            var hist = await RecordFailureAndQuarantineAsync(
                                installation,
                                fail.Item,
                                fail.Sha256,
                                activeIds,
                                fail.Reason,
                                fail.StartedUtc,
                                rollbackTriggered: true,
                                rollbackResult: rollbackResult,
                                markRestoredIfOk: rollbackOk).ConfigureAwait(false);
                            results.Add(hist);
                        }
                    }

                    await RestartProfilesAsync(previouslyActive).ConfigureAwait(false);
                }
            }

            StateChanged?.Invoke();
            return results;
        }
        finally
        {
            executionGate.Release();
        }
    }

    public async Task CancelQueueItemAsync(string queueItemId, CancellationToken token = default)
    {
        var installation = resolveInstallation();
        if (installation is null) return;

        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            int idx = queue.FindIndex(q => q.Id == queueItemId);
            if (idx >= 0 && !queue[idx].State.IsTerminal())
            {
                CleanupDirectoryQuietly(queue[idx].StagingDirectory);
                queue[idx] = queue[idx] with
                {
                    State = PluginUpdateQueueState.Cancelled,
                    LastError = "Cancelada pelo utilizador.",
                    StagingDirectory = null
                };
                currentDoc = currentDoc with { Queue = queue };
                await store.SaveAsync(installation.Root, currentDoc, token).ConfigureAwait(false);
            }
        }
        finally
        {
            stateGate.Release();
        }
        StateChanged?.Invoke();
    }

    public async Task ClearQuarantineAsync(string pluginId, string version, CancellationToken token = default)
    {
        var installation = resolveInstallation();
        if (installation is null) return;

        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var quar = currentDoc.Quarantine.Select(q =>
                q.PluginId.Equals(pluginId, StringComparison.OrdinalIgnoreCase) &&
                PluginSourceResolver.CompareVersions(q.Version, version) == 0
                    ? q with { ManuallyReauthorized = true }
                    : q).ToArray();

            var queue = currentDoc.Queue.Select(q =>
                q.PluginId.Equals(pluginId, StringComparison.OrdinalIgnoreCase) &&
                PluginSourceResolver.CompareVersions(q.TargetVersion, version) == 0 &&
                q.State == PluginUpdateQueueState.Quarantined
                    ? q with { State = PluginUpdateQueueState.Available, LastError = "Reautorizado manualmente para nova tentativa." }
                    : q).ToArray();

            currentDoc = currentDoc with
            {
                Quarantine = quar,
                Queue = queue,
                Settings = currentDoc.Settings with { PriorityAlert = null }
            };
            await store.SaveAsync(installation.Root, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
        StateChanged?.Invoke();
    }

    private async Task<(PluginUpdateQueueItem Item, byte[] ZipBytes, string Sha256, ValidatedPluginPayload Payload)?> PreparePackageForItemAsync(
        Installation installation,
        PluginUpdateQueueItem item,
        InstalledPluginInfo plugin,
        IReadOnlyList<FrameworkStatus> frameworks,
        CancellationToken token)
    {
        long freeBytes = freeSpaceProvider is not null
            ? freeSpaceProvider()
            : GetAvailableFreeBytes(installation.BaseDirectory);
        if (freeBytes < MinimumFreeBytesForUpdate)
        {
            await UpdateQueueItemAsync(installation.Root, item with
            {
                State = PluginUpdateQueueState.Failed,
                AttemptCount = item.AttemptCount + 1,
                LastError = $"Espaço livre insuficiente ({freeBytes / (1024 * 1024)} MiB < 100 MiB)."
            }, token).ConfigureAwait(false);
            return null;
        }

        string stagingDir = Path.Combine(installation.Root, "extensions-staging", "upd-" + Guid.NewGuid().ToString("N")[..10]);
        item = item with
        {
            State = PluginUpdateQueueState.Downloading,
            StagingDirectory = stagingDir,
            LastError = null,
            DeferReason = null
        };
        await UpdateQueueItemAsync(installation.Root, item, token).ConfigureAwait(false);

        byte[] zipBytes;
        try
        {
            zipBytes = await pluginService.DownloadValidatedPackageAsync(item.DownloadUrl, item.ExpectedSha256, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or TimeoutException or IOException)
        {
            // Network/download transient failure -> exponential backoff, NOT quarantine
            int attempts = item.AttemptCount + 1;
            var backoff = TimeSpan.FromMinutes(Math.Min(60, 5 * Math.Pow(2, Math.Max(0, attempts - 1))));
            CleanupDirectoryQuietly(stagingDir);
            await UpdateQueueItemAsync(installation.Root, item with
            {
                State = PluginUpdateQueueState.Failed,
                AttemptCount = attempts,
                NextAttemptUtc = timeProvider.GetUtcNow().Add(backoff),
                LastError = $"Falha temporária de download: {ex.Message}",
                StagingDirectory = null
            }, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (InvalidDataException ex)
        {
            // SHA-256 mismatch or malicious URL -> quarantine version
            CleanupDirectoryQuietly(stagingDir);
            await QuarantineItemDirectlyAsync(installation.Root, item, null, ex.Message).ConfigureAwait(false);
            return null;
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        item = item with { State = PluginUpdateQueueState.Validating };
        await UpdateQueueItemAsync(installation.Root, item, token).ConfigureAwait(false);

        ValidatedPluginPayload payload;
        try
        {
            using var ms = new MemoryStream(zipBytes);
            ArchiveSecurity.ExtractZipSafely(ms, stagingDir, ArchiveSecurity.DefaultMaxExtractedBytes, ArchiveSecurity.DefaultMaxEntries, token);
            payload = PluginPackageValidator.ValidateAndLocatePayload(stagingDir, token);

            var deps = PluginManagerService.EvaluateDependencies(frameworks, payload.RequiredCssApiVersion);
            if (!deps.AllSatisfied)
            {
                CleanupDirectoryQuietly(stagingDir);
                await UpdateQueueItemAsync(installation.Root, item with
                {
                    State = PluginUpdateQueueState.AwaitingMaintenance,
                    DeferReason = deps.SummaryText,
                    StagingDirectory = null
                }, token).ConfigureAwait(false);
                return null;
            }
        }
        catch (InvalidDataException ex)
        {
            CleanupDirectoryQuietly(stagingDir);
            await QuarantineItemDirectlyAsync(installation.Root, item, sha256, ex.Message).ConfigureAwait(false);
            return null;
        }

        return (item, zipBytes, sha256, payload);
    }

    private async Task<string?> CheckSafeMaintenanceWindowAsync(InstanceLaunchProfile[] activeProfiles, CancellationToken token)
    {
        if (rconService is null)
            return "RCON indisponível para confirmar ausência de jogadores nas instâncias ativas.";

        foreach (var prof in activeProfiles)
        {
            var snap = lifecycle.GetSnapshot(prof.Instance.Id);
            if (snap.State != InstanceLifecycleState.Ready)
                return $"Instância '{prof.Instance.Name}' em estado transitório ({snap.StatusLabel}).";

            try
            {
                var status = await rconService.QueryPlayersAsync(prof.Instance.Id, prof.Instance.Port, token).ConfigureAwait(false);
                if (!status.IsParsed)
                    return $"Contagem de jogadores desconhecida em '{prof.Instance.Name}' (não assume 0).";

                int humans = status.Players.Count(p => !p.IsBot);
                if (humans > 0)
                    return $"'{prof.Instance.Name}' tem {humans} jogador(es) conectado(s).";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or System.Net.Sockets.SocketException)
            {
                return $"Falha de consulta RCON em '{prof.Instance.Name}': {ex.Message}";
            }
        }

        return null;
    }

    private async Task RestartProfilesAsync(IReadOnlyList<InstanceLaunchProfile> profiles)
    {
        foreach (var prof in profiles)
        {
            try
            {
                await lifecycle.StartAsync(prof, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private async Task<Dictionary<string, (PluginServerLoadState State, string Detail)>> ValidatePluginsLoadedAsync(
        IReadOnlyList<InstanceLaunchProfile> activeProfiles,
        IReadOnlyList<InstalledPluginInfo> updatedPlugins,
        CancellationToken token)
    {
        var map = new Dictionary<string, (PluginServerLoadState, string)>(StringComparer.OrdinalIgnoreCase);
        if (rconService is null || activeProfiles.Count == 0)
            return map;

        var enabledPlugins = updatedPlugins.Where(p => p.IsEnabled).ToArray();
        if (enabledPlugins.Length == 0)
            return map;

        // Wait for each affected active server to become Ready before RCON checks.
        var readySw = Stopwatch.StartNew();
        while (readySw.Elapsed < PostStartReadyTimeout && !token.IsCancellationRequested)
        {
            if (activeProfiles.All(p => lifecycle.GetSnapshot(p.Instance.Id).State == InstanceLifecycleState.Ready))
                break;
            await Task.Delay(TimeSpan.FromMilliseconds(300), timeProvider, token).ConfigureAwait(false);
        }

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < PostUpdateValidationTimeout && !token.IsCancellationRequested)
        {
            var aggregated = new Dictionary<string, (PluginServerLoadState State, string Detail)>(StringComparer.OrdinalIgnoreCase);
            bool allResolved = true;

            foreach (var target in activeProfiles)
            {
                var targetPlugins = enabledPlugins.Where(p => p.AppliesToInstance(target.Instance.Id)).ToArray();
                if (targetPlugins.Length == 0)
                    continue;

                try
                {
                    var metaVer = await rconService.SendCommandAsync(target.Instance.Id, target.Instance.Port, "meta version", token).ConfigureAwait(false);
                    var metaList = await rconService.SendCommandAsync(target.Instance.Id, target.Instance.Port, "meta list", token).ConfigureAwait(false);
                    var cssPlugins = await rconService.SendCommandAsync(target.Instance.Id, target.Instance.Port, "css_plugins list", token).ConfigureAwait(false);

                    var serverMap = PluginManagerService.ParseServerLoadStates(metaVer, metaList, cssPlugins);
                    bool mmLoaded = serverMap.TryGetValue("metamod:source", out var mmState) && mmState.Item1 == PluginServerLoadState.ConfirmedLoaded;
                    bool cssLoaded = serverMap.TryGetValue("counterstrikesharp", out var cssState) && cssState.Item1 == PluginServerLoadState.ConfirmedLoaded;

                    if (!mmLoaded || !cssLoaded)
                    {
                        allResolved = false;
                        continue;
                    }

                    foreach (var plugin in targetPlugins)
                    {
                        if (!serverMap.TryGetValue(plugin.Name, out var st))
                        {
                            allResolved = false;
                            aggregated[plugin.Name] = (PluginServerLoadState.Unknown, $"Ainda não listado em '{target.Instance.Name}'.");
                        }
                        else if (st.Item1 == PluginServerLoadState.Loading)
                        {
                            allResolved = false;
                            aggregated[plugin.Name] = (PluginServerLoadState.Loading, $"[{target.Instance.Name}] {st.Item2}");
                        }
                        else if (st.Item1 == PluginServerLoadState.FailedToLoad)
                        {
                            aggregated[plugin.Name] = (PluginServerLoadState.FailedToLoad, $"[{target.Instance.Name}] {st.Item2}");
                        }
                        else if (!aggregated.TryGetValue(plugin.Name, out var prev) || prev.State == PluginServerLoadState.ConfirmedLoaded)
                        {
                            aggregated[plugin.Name] = (st.Item1, $"[{target.Instance.Name}] {st.Item2}");
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    allResolved = false;
                }
            }

            map = aggregated;
            if (allResolved && enabledPlugins.All(p => map.ContainsKey(p.Name)))
                return map;

            await Task.Delay(PostUpdateValidationPollInterval, timeProvider, token).ConfigureAwait(false);
        }

        return map;
    }

    private async Task RestoreFilesAndMetadataAsync(Installation installation, PluginUpdateQueueItem item)
    {
        if (string.IsNullOrWhiteSpace(item.SnapshotDirectory) || !Directory.Exists(item.SnapshotDirectory))
            throw new DirectoryNotFoundException($"Snapshot '{item.SnapshotDirectory}' não encontrado.");

        string pluginsRoot = PluginManagerService.ResolveCanonicalPluginsDirectory(installation, item.Scope, item.TargetInstanceId);
        string liveDir = item.PreviouslyEnabled
            ? Path.Combine(pluginsRoot, item.PluginName)
            : Path.Combine(pluginsRoot, "disabled", item.PluginName);

        string altDir = item.PreviouslyEnabled
            ? Path.Combine(pluginsRoot, "disabled", item.PluginName)
            : Path.Combine(pluginsRoot, item.PluginName);

        if (Directory.Exists(altDir))
            Directory.Delete(altDir, true);

        if (Directory.Exists(liveDir))
            Directory.Delete(liveDir, true);

        ArchiveSecurity.CopyDirectorySafely(item.SnapshotDirectory, liveDir);
        await pluginService.RollbackMetadataAsync(installation.Root, item.PluginId, item.PluginName, item.CurrentVersion, CancellationToken.None).ConfigureAwait(false);
    }

    private bool IsQuarantined(string pluginId, string version) =>
        currentDoc.Quarantine.Any(q =>
            q.PluginId.Equals(pluginId, StringComparison.OrdinalIgnoreCase) &&
            PluginSourceResolver.CompareVersions(q.Version, version) == 0 &&
            !q.ManuallyReauthorized);

    private async Task QuarantineItemDirectlyAsync(string root, PluginUpdateQueueItem item, string? sha256, string reason)
    {
        var now = timeProvider.GetUtcNow();
        var quar = currentDoc.Quarantine.ToList();
        if (!quar.Any(q => q.PluginId.Equals(item.PluginId, StringComparison.OrdinalIgnoreCase) &&
                           PluginSourceResolver.CompareVersions(q.Version, item.TargetVersion) == 0 &&
                           !q.ManuallyReauthorized))
        {
            quar.Add(new QuarantinedPluginVersion(
                item.PluginId, item.PluginName, item.Repository, item.TargetVersion, sha256, reason, now,
                "Não aplicado (bloqueado antes da escrita)",
                Scope: item.Scope, TargetInstanceId: item.TargetInstanceId, ScopeLabel: item.ScopeLabel));
        }

        var queue = currentDoc.Queue.Select(q => q.Id == item.Id
            ? q with { State = PluginUpdateQueueState.Quarantined, LastError = reason, StagingDirectory = null }
            : q).ToArray();

        var hist = currentDoc.History.ToList();
        hist.Add(new PluginUpdateHistoryEntry(
            Guid.NewGuid().ToString("N")[..12], item.PluginId, item.PluginName, item.CurrentVersion, item.TargetVersion,
            now, item.Origin, sha256, [], TimeSpan.Zero, "Em quarentena (falha de validação)", null, false, null, reason,
            Scope: item.Scope, TargetInstanceId: item.TargetInstanceId, ScopeLabel: item.ScopeLabel));

        currentDoc = currentDoc with { Queue = queue, Quarantine = quar, History = hist };
        await SaveCurrentLockedAsync(root, CancellationToken.None).ConfigureAwait(false);
        StateChanged?.Invoke();
    }

    private async Task<PluginUpdateHistoryEntry> RecordFailureAndQuarantineAsync(
        Installation installation,
        PluginUpdateQueueItem item,
        string sha256,
        IReadOnlyList<string> affectedIds,
        string reason,
        DateTimeOffset startedUtc,
        bool rollbackTriggered,
        string? rollbackResult,
        bool markRestoredIfOk = false)
    {
        var now = timeProvider.GetUtcNow();
        var quar = currentDoc.Quarantine.ToList();
        quar.RemoveAll(q => q.PluginId.Equals(item.PluginId, StringComparison.OrdinalIgnoreCase) &&
                            PluginSourceResolver.CompareVersions(q.Version, item.TargetVersion) == 0);
        quar.Add(new QuarantinedPluginVersion(
            item.PluginId,
            item.PluginName,
            item.Repository,
            item.TargetVersion,
            sha256,
            reason,
            now,
            rollbackResult ?? (rollbackTriggered ? "Rollback executado" : "Sem rollback"),
            Scope: item.Scope,
            TargetInstanceId: item.TargetInstanceId,
            ScopeLabel: item.ScopeLabel));

        var queueState = markRestoredIfOk ? PluginUpdateQueueState.Quarantined : PluginUpdateQueueState.Failed;
        var queue = currentDoc.Queue.Select(q => q.Id == item.Id
            ? q with { State = queueState, LastError = reason, StagingDirectory = null }
            : q).ToArray();

        var entry = new PluginUpdateHistoryEntry(
            Guid.NewGuid().ToString("N")[..12],
            item.PluginId,
            item.PluginName,
            item.CurrentVersion,
            item.TargetVersion,
            now,
            item.Origin,
            sha256,
            affectedIds,
            now - startedUtc,
            markRestoredIfOk ? "Revertida e em quarentena" : "Falhou",
            item.SnapshotDirectory,
            rollbackTriggered,
            rollbackResult,
            reason,
            Scope: item.Scope,
            TargetInstanceId: item.TargetInstanceId,
            ScopeLabel: item.ScopeLabel);

        var hist = currentDoc.History.ToList();
        hist.Add(entry);
        currentDoc = currentDoc with { Queue = queue, Quarantine = quar, History = hist };
        await SaveCurrentLockedAsync(installation.Root, CancellationToken.None).ConfigureAwait(false);
        return entry;
    }

    private async Task UpdateQueueItemAsync(string root, PluginUpdateQueueItem updated, CancellationToken token)
    {
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            int idx = queue.FindIndex(q => q.Id == updated.Id);
            if (idx >= 0) queue[idx] = updated;
            else queue.Add(updated);
            currentDoc = currentDoc with { Queue = queue };
            await store.SaveAsync(root, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
    }

    private async Task AppendHistoryAsync(string root, PluginUpdateHistoryEntry entry)
    {
        await stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var hist = currentDoc.History.ToList();
            hist.Add(entry);
            currentDoc = currentDoc with { History = hist };
            await store.SaveAsync(root, currentDoc, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
    }

    private async Task SetPriorityAlertAsync(string root, string alert)
    {
        await stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            currentDoc = currentDoc with { Settings = currentDoc.Settings with { PriorityAlert = alert } };
            await store.SaveAsync(root, currentDoc, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
    }

    private async Task SaveCurrentLockedAsync(string root, CancellationToken token)
    {
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await store.SaveAsync(root, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
    }

    private static IReadOnlyList<PluginUpdateQueueItem> TrimQueue(List<PluginUpdateQueueItem> queue)
    {
        var active = queue.Where(q => !q.State.IsTerminal()).ToList();
        var terminal = queue.Where(q => q.State.IsTerminal()).TakeLast(60).ToList();
        return terminal.Concat(active).ToArray();
    }

    private static long GetAvailableFreeBytes(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(root))
                return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { }
        return 0;
    }

    private static void CleanupDirectoryQuietly(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch { }
    }

    private static void CleanupStaleStagingFolders(string root)
    {
        string stagingRoot = Path.Combine(root, "extensions-staging");
        if (!Directory.Exists(stagingRoot)) return;
        foreach (string dir in Directory.EnumerateDirectories(stagingRoot, "upd-*"))
            CleanupDirectoryQuietly(dir);
    }

    private async Task<(IReadOnlyList<PluginUpdateHistoryEntry> Results, MaintenanceHandlerResult Outcome)> ApplyPreparedBatchUnderOrchestratorAsync(
        Installation installation,
        List<(PluginUpdateQueueItem Item, byte[] ZipBytes, string Sha256, ValidatedPluginPayload Payload, InstalledPluginInfo Plugin)> prepared,
        InstanceLaunchProfile[] allProfiles,
        MaintenanceExecutionContext ctx,
        bool deferRestartToOuterBatch,
        CancellationToken token)
    {
        var results = new List<PluginUpdateHistoryEntry>();
        var previouslyActive = allProfiles
            .Where(p => ctx.PreviouslyActiveInstanceIds.Contains(p.Instance.Id, StringComparer.Ordinal))
            .ToList();
        string[] activeIds = previouslyActive.Select(p => p.Instance.Id).ToArray();

        var appliedItems = new List<(PluginUpdateQueueItem Item, InstalledPluginInfo Plugin, string Sha256, DateTimeOffset StartedUtc)>();
        string? firstSnapshot = null;

        await ctx.ReportStateAsync(MaintenanceOperationState.BackingUp, "A criar snapshot e backup pré-atualização", null, null, CancellationToken.None).ConfigureAwait(false);

        using (var physLock = await ctx.AcquirePhysicalWriteLockAsync(token).ConfigureAwait(false))
        {
            if (backupService is not null)
            {
                try
                {
                    await backupService.CreateRecoveryPointAsync("Pré-atualização de plugins", BackupComponents.Extensions, null, token).ConfigureAwait(false);
                }
                catch { }
            }

            foreach (var entry in prepared)
            {
                var swStart = timeProvider.GetUtcNow();
                var item = entry.Item;
                try
                {
                    string stamp = swStart.ToString("yyyyMMdd-HHmmss");
                    string snapDir = Path.Combine(installation.Root, "extensions-backups", $"{stamp}-upd-{entry.Plugin.Name}");
                    firstSnapshot ??= snapDir;

                    await UpdateQueueItemAsync(installation.Root, item with
                    {
                        State = PluginUpdateQueueState.CreatingBackup,
                        PreviouslyActiveInstanceIds = activeIds,
                        SnapshotDirectory = snapDir
                    }, CancellationToken.None).ConfigureAwait(false);

                    ArchiveSecurity.CopyDirectorySafely(entry.Plugin.DirectoryPath, snapDir);
                    PluginConfigMerger.VerifyPluginSnapshot(entry.Plugin.DirectoryPath, snapDir, entry.Plugin.Name);
                    item = item with { SnapshotDirectory = snapDir, PreviouslyActiveInstanceIds = activeIds };

                    await ctx.ReportStateAsync(MaintenanceOperationState.Applying, $"A atualizar {entry.Plugin.Name} v{item.TargetVersion}", null, null, CancellationToken.None).ConfigureAwait(false);
                    await UpdateQueueItemAsync(installation.Root, item with { State = PluginUpdateQueueState.Updating }, CancellationToken.None).ConfigureAwait(false);

                    var updatedPlugin = await pluginService.ApplyPreparedZipBytesAsync(
                        installation,
                        entry.ZipBytes,
                        PluginSourceKind.GitHubRelease,
                        $"{item.Repository}@{item.TargetVersion} ({item.AssetName})",
                        item.Repository,
                        $"https://github.com/{item.Repository}",
                        item.TargetVersion,
                        item.TargetVersion,
                        item.AssetName,
                        entry.Plugin.Author,
                        entry.Plugin.Description,
                        entry.Plugin.UpdatePolicy,
                        entry.Plugin.IncludePrereleases,
                        CancellationToken.None,
                        acquireMaintenanceLock: false,
                        scope: entry.Plugin.Scope,
                        targetInstanceId: entry.Plugin.TargetInstanceId).ConfigureAwait(false);

                    if (!entry.Item.PreviouslyEnabled && updatedPlugin.IsEnabled)
                        await pluginService.SetPluginEnabledAsync(installation, updatedPlugin, enable: false, acquireMaintenanceLock: false, CancellationToken.None).ConfigureAwait(false);

                    CleanupDirectoryQuietly(item.StagingDirectory);
                    item = item with { StagingDirectory = null };
                    appliedItems.Add((item, updatedPlugin, entry.Sha256, swStart));
                }
                catch (Exception ex)
                {
                    CleanupDirectoryQuietly(item.StagingDirectory);
                    await RecordFailureAndQuarantineAsync(installation, item, entry.Sha256, activeIds, ex.Message, swStart, rollbackTriggered: false, rollbackResult: null).ConfigureAwait(false);
                }
            }
        }

        if (appliedItems.Count == 0)
        {
            if (previouslyActive.Count > 0 && !deferRestartToOuterBatch)
            {
                await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar servidores após falha na escrita", null, null, CancellationToken.None).ConfigureAwait(false);
                await RestartProfilesAsync(previouslyActive).ConfigureAwait(false);
            }
            StateChanged?.Invoke();
            return (results, new MaintenanceHandlerResult(false, "Nenhum plugin pôde ser atualizado com segurança.", ShouldQuarantine: true, RollbackSucceeded: true));
        }

        if (previouslyActive.Count == 0 || deferRestartToOuterBatch)
        {
            foreach (var applied in appliedItems)
            {
                var nowDone = timeProvider.GetUtcNow();
                await UpdateQueueItemAsync(installation.Root, applied.Item with
                {
                    State = PluginUpdateQueueState.Completed,
                    DeferReason = null,
                    LastError = null
                }, CancellationToken.None).ConfigureAwait(false);

                var hist = new PluginUpdateHistoryEntry(
                    Guid.NewGuid().ToString("N")[..12],
                    applied.Item.PluginId,
                    applied.Item.PluginName,
                    applied.Item.CurrentVersion,
                    applied.Item.TargetVersion,
                    nowDone,
                    applied.Item.Origin,
                    applied.Sha256,
                    [],
                    nowDone - applied.StartedUtc,
                    "Instalado (servidores parados; carregamento será validado no próximo arranque)",
                    applied.Item.SnapshotDirectory,
                    false,
                    null,
                    null,
                    Scope: applied.Item.Scope,
                    TargetInstanceId: applied.Item.TargetInstanceId,
                    ScopeLabel: applied.Item.ScopeLabel);
                await AppendHistoryAsync(installation.Root, hist).ConfigureAwait(false);
                results.Add(hist);
            }
            StateChanged?.Invoke();
            return (results, new MaintenanceHandlerResult(true, $"Atualizado(s) {appliedItems.Count} plugin(s) em base parada.", BackupReference: firstSnapshot));
        }

        foreach (var applied in appliedItems)
            await UpdateQueueItemAsync(installation.Root, applied.Item with { State = PluginUpdateQueueState.ValidatingLoad }, CancellationToken.None).ConfigureAwait(false);

        await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar instâncias ativas", null, null, CancellationToken.None).ConfigureAwait(false);
        await RestartProfilesAsync(previouslyActive).ConfigureAwait(false);

        await ctx.ReportStateAsync(MaintenanceOperationState.Validating, "A validar carregamento via RCON", null, null, CancellationToken.None).ConfigureAwait(false);

        var failedValidation = new List<(PluginUpdateQueueItem Item, string Sha256, DateTimeOffset StartedUtc, string Reason)>();
        var passedValidation = new List<(PluginUpdateQueueItem Item, string Sha256, DateTimeOffset StartedUtc)>();
        var validationResults = await ValidatePluginsLoadedAsync(previouslyActive, appliedItems.Select(a => a.Plugin).ToArray(), token).ConfigureAwait(false);

        foreach (var applied in appliedItems)
        {
            if (!applied.Item.PreviouslyEnabled)
            {
                passedValidation.Add((applied.Item, applied.Sha256, applied.StartedUtc));
                continue;
            }

            if (validationResults.TryGetValue(applied.Plugin.Name, out var stateInfo) &&
                stateInfo.State == PluginServerLoadState.ConfirmedLoaded)
            {
                passedValidation.Add((applied.Item, applied.Sha256, applied.StartedUtc));
            }
            else
            {
                string failReason = validationResults.TryGetValue(applied.Plugin.Name, out var info)
                    ? $"Validação pós-atualização falhou ({info.State}: {info.Detail})."
                    : "Timeout ao aguardar confirmação de carregamento (LOADED) via RCON.";
                failedValidation.Add((applied.Item, applied.Sha256, applied.StartedUtc, failReason));
            }
        }

        foreach (var pass in passedValidation)
        {
            var nowDone = timeProvider.GetUtcNow();
            await UpdateQueueItemAsync(installation.Root, pass.Item with
            {
                State = PluginUpdateQueueState.Completed,
                DeferReason = null,
                LastError = null
            }, CancellationToken.None).ConfigureAwait(false);

            var hist = new PluginUpdateHistoryEntry(
                Guid.NewGuid().ToString("N")[..12],
                pass.Item.PluginId,
                pass.Item.PluginName,
                pass.Item.CurrentVersion,
                pass.Item.TargetVersion,
                nowDone,
                pass.Item.Origin,
                pass.Sha256,
                activeIds,
                nowDone - pass.StartedUtc,
                "Concluída e confirmada via RCON",
                pass.Item.SnapshotDirectory,
                false,
                null,
                null,
                Scope: pass.Item.Scope,
                TargetInstanceId: pass.Item.TargetInstanceId,
                ScopeLabel: pass.Item.ScopeLabel);
            await AppendHistoryAsync(installation.Root, hist).ConfigureAwait(false);
            results.Add(hist);
        }

        if (failedValidation.Count > 0)
        {
            await ctx.ReportStateAsync(MaintenanceOperationState.RollingBack, "A reverter atualização após falha de validação RCON", null, null, CancellationToken.None).ConfigureAwait(false);
            foreach (var prof in previouslyActive)
            {
                autoRecovery.MarkIntentionalStop(prof.Instance.Id);
                await lifecycle.StopAsync(prof.Instance.Id, CancellationToken.None).ConfigureAwait(false);
            }

            bool allRollbackOk = true;
            var failMsgs = new List<string>();
            using (await ctx.AcquirePhysicalWriteLockAsync(CancellationToken.None).ConfigureAwait(false))
            {
                foreach (var fail in failedValidation)
                {
                    await UpdateQueueItemAsync(installation.Root, fail.Item with { State = PluginUpdateQueueState.Restoring }, CancellationToken.None).ConfigureAwait(false);
                    string rollbackResult;
                    bool rollbackOk = false;
                    try
                    {
                        await RestoreFilesAndMetadataAsync(installation, fail.Item).ConfigureAwait(false);
                        rollbackOk = true;
                        rollbackResult = $"Versão v{fail.Item.CurrentVersion} restaurada com sucesso.";
                    }
                    catch (Exception ex)
                    {
                        allRollbackOk = false;
                        rollbackResult = $"FALHA NO ROLLBACK: {ex.Message}";
                        await SetPriorityAlertAsync(installation.Root, $"Falha crítica no restauro de '{fail.Item.PluginName}': {ex.Message}").ConfigureAwait(false);
                    }

                    failMsgs.Add(fail.Reason);
                    var hist = await RecordFailureAndQuarantineAsync(
                        installation,
                        fail.Item,
                        fail.Sha256,
                        activeIds,
                        fail.Reason,
                        fail.StartedUtc,
                        rollbackTriggered: true,
                        rollbackResult: rollbackResult,
                        markRestoredIfOk: rollbackOk).ConfigureAwait(false);
                    results.Add(hist);
                }
            }

            await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar servidores após rollback", null, null, CancellationToken.None).ConfigureAwait(false);
            await RestartProfilesAsync(previouslyActive).ConfigureAwait(false);

            StateChanged?.Invoke();
            return (results, new MaintenanceHandlerResult(
                false,
                string.Join(" | ", failMsgs),
                ShouldQuarantine: true,
                RollbackSucceeded: allRollbackOk,
                RollbackDetail: allRollbackOk ? "Rollback automático concluído." : "Falha parcial/crítica no rollback.",
                BackupReference: firstSnapshot,
                RequiresRecovery: !allRollbackOk));
        }

        StateChanged?.Invoke();
        return (results, new MaintenanceHandlerResult(true, $"Atualizado(s) {passedValidation.Count} plugin(s) e confirmado(s) via RCON.", BackupReference: firstSnapshot));
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await lifetimeCts.CancelAsync().ConfigureAwait(false);
        lifetimeCts.Dispose();
        stateGate.Dispose();
        executionGate.Dispose();
    }
}
