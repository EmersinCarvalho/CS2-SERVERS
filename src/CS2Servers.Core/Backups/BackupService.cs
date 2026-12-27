using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Backups;

public sealed partial class BackupService
{
    public const int CurrentFormatVersion = 1;
    public static string ManagerVersion => AppMetadata.Version;
    public const long MinBackupExtractedBytes = 64L * 1024 * 1024;
    public const long DefaultMaxBackupExtractedBytes = 1024L * 1024 * 1024;
    public const long AbsoluteMaxBackupExtractedBytes = 4L * 1024 * 1024 * 1024;
    public const long MaxBackupExtractedBytes = DefaultMaxBackupExtractedBytes;
    public const int MaxBackupEntries = 10_000;
    private const long DiskBufferBytes = 10L * 1024 * 1024;

    public static long ResolveEffectiveMaxExtractedBytes(BackupSettings? settings)
    {
        if (settings?.MaxExtractedBytes is not long raw || raw <= 0)
            return DefaultMaxBackupExtractedBytes;
        return Math.Clamp(raw, MinBackupExtractedBytes, AbsoluteMaxBackupExtractedBytes);
    }

    [GeneratedRegex(@"[^a-zA-Z0-9._-]+")]
    private static partial Regex SafeFileNameRegex();

    [GeneratedRegex(@"^servermaster-([a-zA-Z0-9_-]+)\.cfg$", RegexOptions.IgnoreCase)]
    private static partial Regex ServerMasterCfgRegex();

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string profileDirectory;
    private readonly Func<Installation?> resolveInstallation;
    private readonly InstanceLifecycleManager? lifecycle;
    private readonly Func<bool> isProfileModeActive;
    private readonly BackupMetadataStore metadataStore;
    private readonly TimeProvider timeProvider;
    private readonly Func<string, long> freeSpaceProvider;
    private readonly Action? onBeforeCommitForTest;
    private readonly MaintenanceOrchestratorService? orchestrator;
    private readonly SemaphoreSlim operationGate = new(1, 1);

    public BackupService(
        string profileDirectory,
        Func<Installation?> resolveInstallation,
        InstanceLifecycleManager? lifecycle,
        Func<bool> isProfileModeActive,
        BackupMetadataStore? metadataStore = null,
        TimeProvider? timeProvider = null,
        Func<string, long>? freeSpaceProvider = null,
        Action? onBeforeCommitForTest = null,
        MaintenanceOrchestratorService? orchestrator = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.resolveInstallation = resolveInstallation;
        this.lifecycle = lifecycle;
        this.isProfileModeActive = isProfileModeActive;
        this.metadataStore = metadataStore ?? new BackupMetadataStore(this.profileDirectory);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.freeSpaceProvider = freeSpaceProvider ?? (p => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(p))!).AvailableFreeSpace);
        this.onBeforeCommitForTest = onBeforeCommitForTest;
        this.orchestrator = orchestrator;
    }

    public BackupMetadataStore MetadataStore => metadataStore;

    public Task<BackupSettings> GetSettingsAsync(CancellationToken token = default) =>
        metadataStore.LoadSettingsAsync(token);

    public async Task SaveSettingsAsync(BackupSettings settings, CancellationToken token = default)
    {
        ValidateStorageDirectory(settings.StorageDirectory);
        var normalized = settings with { StorageDirectory = Path.GetFullPath(settings.StorageDirectory) };
        await metadataStore.SaveSettingsAsync(normalized, token);
    }

    public async Task<IReadOnlyList<BackupCatalogEntry>> ListBackupsAsync(CancellationToken token = default)
    {
        var entries = await metadataStore.LoadIndexAsync(token);
        return entries.Where(e => File.Exists(e.FilePath)).ToArray();
    }

    public Task<IReadOnlyList<BackupHistoryEntry>> ListHistoryAsync(CancellationToken token = default) =>
        metadataStore.LoadHistoryAsync(token);

    public async Task<BackupCatalogEntry> CreateBackupAsync(
        CreateBackupRequest request,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        if (orchestrator is not null && resolveInstallation() is { } inst)
        {
            string? basePath = inst.BaseDirectory;
            if (!string.IsNullOrWhiteSpace(basePath))
            {
                return await orchestrator.ExecuteCoordinatedActionAsync(
                    new MaintenanceOperationRequest(
                        MaintenanceOperationKind.Backup,
                        MaintenanceOperationOrigin.Manual,
                        $"Backup: {request.Name}",
                        basePath,
                        string.IsNullOrWhiteSpace(request.TargetInstanceId) ? [] : [request.TargetInstanceId],
                        ForceAuthorization: true),
                    async (_, ctx, ct) =>
                    {
                        if (!await operationGate.WaitAsync(0, ct).ConfigureAwait(false))
                            throw new InvalidOperationException("Já existe uma operação de backup ou restauro em curso.");
                        try
                        {
                            await ctx.ReportStateAsync(MaintenanceOperationState.BackingUp, "A gerar backup", null, request.Name, ct).ConfigureAwait(false);
                            var created = await CreateBackupCoreAsync(request, progress, ct).ConfigureAwait(false);
                            return (created, new MaintenanceHandlerResult(true, $"Backup criado ({Path.GetFileName(created.FilePath)}).", BackupReference: created.FilePath));
                        }
                        finally
                        {
                            operationGate.Release();
                        }
                    },
                    token).ConfigureAwait(false);
            }
        }

        if (!await operationGate.WaitAsync(0, token))
            throw new InvalidOperationException("Já existe uma operação de backup ou restauro em curso.");
        try
        {
            return await CreateBackupCoreAsync(request, progress, token);
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task<BackupCatalogEntry?> CreateRecoveryPointAsync(
        string triggerLabel,
        BackupComponents components,
        string? instanceId = null,
        CancellationToken token = default)
    {
        if (!isProfileModeActive())
            return null;

        var settings = await metadataStore.LoadSettingsAsync(token);
        if (!settings.AutoRecoveryPointsEnabled)
            return null;

        if (!await operationGate.WaitAsync(0, token))
            return null;

        try
        {
            var effectiveComponents = (components == BackupComponents.None ? BackupComponents.DefaultFull : components)
                & ~BackupComponents.LogsAndHistory;
            var mode = string.IsNullOrWhiteSpace(instanceId) ? BackupMode.Custom : BackupMode.SingleInstance;
            var request = new CreateBackupRequest(
                $"Ponto-{triggerLabel}",
                $"Ponto de recuperação automático ({triggerLabel})",
                mode,
                effectiveComponents,
                BackupPortabilityMode.LocalProtected,
                instanceId,
                settings.StorageDirectory,
                null,
                IsProtected: false,
                IsRecoveryPoint: true,
                RecoveryTrigger: triggerLabel);

            var created = await CreateBackupCoreAsync(request, null, token);
            await ApplyRetentionCoreAsync(token);
            return created;
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task<BackupVerificationResult> VerifyBackupAsync(
        string backupPath,
        CancellationToken token = default)
    {
        if (!await operationGate.WaitAsync(0, token))
            throw new InvalidOperationException("Já existe uma operação de backup ou restauro em curso.");
        try
        {
            return await VerifyBackupCoreAsync(backupPath, updateIndex: true, token);
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task<BackupCatalogEntry> ExportBackupAsync(
        string sourceBackupPath,
        string destinationFilePath,
        BackupPortabilityMode targetPortability,
        string? passphrase = null,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        if (targetPortability == BackupPortabilityMode.LocalProtected)
            throw new ArgumentException("Escolha um modo portátil para exportar o backup.");

        if (!await operationGate.WaitAsync(0, token))
            throw new InvalidOperationException("Já existe uma operação de backup ou restauro em curso.");

        DateTimeOffset started = timeProvider.GetUtcNow();
        string fullSource = Path.GetFullPath(sourceBackupPath);
        string fullDest = Path.GetFullPath(destinationFilePath);
        string staging = Path.Combine(Path.GetTempPath(), "cs2v2-export-" + Guid.NewGuid().ToString("N"));
        string tmpZip = fullDest + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            var settings = await metadataStore.LoadSettingsAsync(token);
            long maxExtractedBytes = ResolveEffectiveMaxExtractedBytes(settings);

            progress?.Report("A verificar backup de origem…");
            var verify = await VerifyBackupCoreAsync(fullSource, updateIndex: true, token);
            if (verify.State != BackupIntegrityState.Verified || verify.Manifest is null)
                throw new InvalidDataException($"O backup de origem não é válido: {verify.Summary}");

            string destDir = Path.GetDirectoryName(fullDest) ?? throw new ArgumentException("Destino inválido.");
            ValidateStorageDirectory(destDir);
            Directory.CreateDirectory(destDir);
            ArchiveSecurity.EnsureNoReparsePoints(fullDest);

            await using (var fs = File.OpenRead(fullSource))
                ArchiveSecurity.ExtractZipSafely(fs, staging, maxExtractedBytes, MaxBackupEntries, token);

            var payloadFiles = new List<BackupPayloadSource>();
            var credentialsNotice = new List<string>();
            var credSecrets = new List<PortableCredentialEntry>();
            var installation = resolveInstallation();

            foreach (var f in verify.Manifest.Files)
            {
                token.ThrowIfCancellationRequested();
                string stagedFile = Path.Combine(staging, f.ArchivePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(stagedFile)) continue;

                if (f.ArchivePath.Equals("files/profile/instances.json", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] raw = await File.ReadAllBytesAsync(stagedFile, token);
                    byte[] decoded = TryDecodeProfileBytes(raw);
                    var doc = JsonNode.Parse(decoded) as JsonObject ?? throw new InvalidDataException("instances.json inválido.");

                    if (doc["instances"] is JsonArray arr)
                    {
                        foreach (var node in arr.OfType<JsonObject>())
                        {
                            string id = node["id"]?.GetValue<string>() ?? "";
                            string? pw = (node["config"] as JsonObject)?["password"]?.GetValue<string>();
                            string? rconPw = installation is not null ? await TryReadProtectedRconSecretAsync(installation.Root, id, token) : null;
                            if (!string.IsNullOrEmpty(pw) || !string.IsNullOrEmpty(rconPw))
                                credSecrets.Add(new PortableCredentialEntry(id, pw, rconPw));
                        }
                    }

                    var strippedDoc = BackupCrypto.StripPasswordsFromInstancesDocument(doc, out var stripped);
                    credentialsNotice.AddRange(stripped);
                    AddMemoryPayload(payloadFiles, f.ArchivePath, f.Component, Encoding.UTF8.GetBytes(strippedDoc.ToJsonString(JsonOptions)));
                }
                else if (f.ArchivePath.EndsWith(".rcon.protected", StringComparison.OrdinalIgnoreCase))
                {
                    string instanceId = ExtractInstanceIdFromRconPath(f.ArchivePath);
                    if (targetPortability == BackupPortabilityMode.PortableNoCredentials && !string.IsNullOrEmpty(instanceId))
                        credentialsNotice.Add($"{instanceId}: palavra-passe RCON omitida (será gerada nova)");
                    else if (!string.IsNullOrEmpty(instanceId))
                    {
                        byte[] raw = await File.ReadAllBytesAsync(stagedFile, token);
                        string? secret = TryDecodeStringSecret(raw);
                        if (!string.IsNullOrEmpty(secret))
                        {
                            var existing = credSecrets.FirstOrDefault(c => c.InstanceId == instanceId);
                            if (existing is null)
                                credSecrets.Add(new PortableCredentialEntry(instanceId, null, secret));
                            else if (string.IsNullOrEmpty(existing.RconPassword))
                            {
                                credSecrets.Remove(existing);
                                credSecrets.Add(existing with { RconPassword = secret });
                            }
                        }
                    }
                }
                else if (f.Component == BackupComponents.ServerCfgs && f.ArchivePath.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
                {
                    string cfg = await File.ReadAllTextAsync(stagedFile, token);
                    string cleanCfg = BackupCrypto.SanitizeCfgForPortableExport(cfg);
                    AddMemoryPayload(payloadFiles, f.ArchivePath, f.Component, Encoding.UTF8.GetBytes(cleanCfg));
                }
                else if (f.Component == BackupComponents.Extensions && IsPortableSanitizableConfig(stagedFile))
                {
                    string cfgText = await File.ReadAllTextAsync(stagedFile, token);
                    string clean = BackupCrypto.SanitizePluginConfigForPortableExport(cfgText, Path.GetExtension(stagedFile), out bool redacted);
                    if (redacted)
                        credentialsNotice.Add($"{f.ArchivePath}: segredos removidos na exportação portátil");
                    AddMemoryPayload(payloadFiles, f.ArchivePath, f.Component, Encoding.UTF8.GetBytes(clean));
                }
                else if (f.Component == BackupComponents.LogsAndHistory || f.ArchivePath.Equals("files/profile/automations.json", StringComparison.OrdinalIgnoreCase))
                {
                    string rawText = await File.ReadAllTextAsync(stagedFile, token);
                    string cleanText = BackupCrypto.SanitizeLogOrHistoryForPortableExport(rawText);
                    AddMemoryPayload(payloadFiles, f.ArchivePath, f.Component, Encoding.UTF8.GetBytes(cleanText));
                }
                else
                {
                    AddFilePayload(payloadFiles, f.ArchivePath, f.Component, stagedFile);
                }
            }

            if (targetPortability == BackupPortabilityMode.PortableNoCredentials)
                credentialsNotice = credentialsNotice.Distinct(StringComparer.Ordinal).ToList();
            else
                credentialsNotice = credSecrets.Select(c => $"{c.InstanceId}: credenciais portáteis protegidas por palavra-passe").Distinct(StringComparer.Ordinal).ToList();

            string exportId = Guid.NewGuid().ToString("N")[..12];
            byte[]? encVault = targetPortability == BackupPortabilityMode.PortableEncryptedCredentials
                ? BackupCrypto.EncryptWithPassphrase(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(credSecrets)), passphrase)
                : null;

            long totalUncompressed = payloadFiles.Sum(p => p.Length) + (encVault?.Length ?? 0);
            if (totalUncompressed > maxExtractedBytes)
                throw new InvalidDataException($"O conteúdo selecionado ({totalUncompressed / (1024 * 1024)} MiB) excede o limite de segurança configurado ({maxExtractedBytes / (1024 * 1024)} MiB).");
            if (freeSpaceProvider(destDir) < totalUncompressed + DiskBufferBytes)
                throw new IOException("Espaço em disco insuficiente no destino de exportação.");

            var manifestEntries = new List<BackupFileEntry>(payloadFiles.Count);
            await using (var fs = new FileStream(tmpZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var p in payloadFiles)
                {
                    token.ThrowIfCancellationRequested();
                    manifestEntries.Add(await WritePayloadSourceAsync(zip, p, token).ConfigureAwait(false));
                }

                if (encVault is not null)
                {
                    var encEntry = zip.CreateEntry("credentials.enc", CompressionLevel.NoCompression);
                    await using var es = encEntry.Open();
                    await es.WriteAsync(encVault, token);
                }

                var manifest = verify.Manifest with
                {
                    Id = exportId,
                    Name = verify.Manifest.Name + " (Portátil)",
                    CreatedAtUtc = timeProvider.GetUtcNow(),
                    ManagerVersion = ManagerVersion,
                    Portability = targetPortability,
                    TotalUncompressedBytes = totalUncompressed,
                    Files = manifestEntries,
                    CredentialsRequiringReconfiguration = credentialsNotice
                };
                byte[] manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, JsonOptions));
                var mEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                await using var ms = mEntry.Open();
                await ms.WriteAsync(manifestBytes, token);
            }

            File.Move(tmpZip, fullDest, true);
            var postVerify = await VerifyBackupCoreAsync(fullDest, updateIndex: false, token);
            if (postVerify.State != BackupIntegrityState.Verified || postVerify.Manifest is null)
                throw new InvalidDataException($"Falha na verificação pós-exportação: {postVerify.Summary}");

            var catalogEntry = new BackupCatalogEntry(
                exportId, fullDest, postVerify.Manifest.Name, postVerify.Manifest.Description,
                postVerify.Manifest.CreatedAtUtc, postVerify.Manifest.Mode, targetPortability,
                postVerify.Manifest.Components, postVerify.Manifest.InstanceIds,
                new FileInfo(fullDest).Length, false, false, null,
                BackupIntegrityState.Verified, timeProvider.GetUtcNow(), postVerify.Summary);

            await metadataStore.AppendHistoryAsync(new BackupHistoryEntry(
                Guid.NewGuid().ToString("N"), started, timeProvider.GetUtcNow(),
                "Exportação portátil", catalogEntry.Name, "Concluída",
                catalogEntry.ArchiveSizeBytes, $"Exportado para {fullDest}."), CancellationToken.None);

            progress?.Report("Exportação concluída e verificada.");
            return catalogEntry;
        }
        finally
        {
            if (File.Exists(tmpZip)) TryDeleteFile(tmpZip);
            TryDeleteDirectory(staging);
            operationGate.Release();
        }
    }

    public async Task<RestorePreview> PreviewRestoreAsync(
        string backupPath,
        RestoreOptions options,
        CancellationToken token = default)
    {
        var verify = await VerifyBackupCoreAsync(backupPath, updateIndex: true, token);
        if (verify.State != BackupIntegrityState.Verified || verify.Manifest is null)
        {
            return new RestorePreview(verify, [], [], [], [], [], CanProceed: false);
        }

        var selectedFiles = FilterManifestFiles(verify.Manifest, options);
        var affectedIds = ResolveAffectedInstanceIds(verify.Manifest, selectedFiles, options);

        var blocking = new List<string>();
        bool affectsShared = selectedFiles.Any(f =>
            (f.Component == BackupComponents.Extensions && f.ArchivePath.StartsWith("files/install/cs2-base/game/csgo/addons/", StringComparison.OrdinalIgnoreCase))
            || f.Component == BackupComponents.ServerCfgs);
        if (lifecycle is not null)
        {
            var idsToCheck = new HashSet<string>(affectedIds, StringComparer.Ordinal);
            if (affectsShared)
            {
                var current = await TryLoadCurrentInstancesAsync(token);
                if (current is not null)
                {
                    foreach (var node in (current["instances"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        if (node["id"]?.GetValue<string>() is string cid)
                            idsToCheck.Add(cid);
                    }
                }
            }

            foreach (string id in idsToCheck)
            {
                var snap = lifecycle.GetSnapshot(id);
                if (snap.State is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated
                    or InstanceLifecycleState.Ready or InstanceLifecycleState.Stopping or InstanceLifecycleState.ExternalConflict)
                {
                    blocking.Add($"{id} ({snap.State})");
                }
            }
        }

        var conflicts = new List<RestoreConflict>();
        var currentDoc = await TryLoadCurrentInstancesAsync(token);
        if (options.ImportAsNewInstance)
        {
            if (string.IsNullOrWhiteSpace(options.NewInstanceId))
                conflicts.Add(new RestoreConflict("ID", "", "Indique o novo identificador da instância."));
            else if (currentDoc?["instances"] is JsonArray existingArr)
            {
                if (existingArr.OfType<JsonObject>().Any(x => string.Equals(x["id"]?.GetValue<string>(), options.NewInstanceId.Trim(), StringComparison.OrdinalIgnoreCase)))
                    conflicts.Add(new RestoreConflict("ID duplicado", options.NewInstanceId.Trim(), $"Já existe uma instância com ID '{options.NewInstanceId.Trim()}'."));
                if (options.NewInstancePort is int np &&
                    existingArr.OfType<JsonObject>().Any(x => x["archived"]?.GetValue<bool>() != true && (x["config"] as JsonObject)?["port"]?.GetValue<int>() == np))
                {
                    conflicts.Add(new RestoreConflict("Porta ocupada", np.ToString(), $"A porta {np} já está atribuída a outra instância ativa."));
                }
            }
        }
        else if (currentDoc?["instances"] is JsonArray existingArr && selectedFiles.Any(f => f.Component == BackupComponents.Instances))
        {
            foreach (string id in affectedIds)
            {
                if (existingArr.OfType<JsonObject>().Any(x => string.Equals(x["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase)))
                    conflicts.Add(new RestoreConflict("Substituição de instância", id, $"A configuração existente da instância '{id}' será substituída."));
            }
        }

        string? installSettingFile = Path.Combine(profileDirectory, "installation-path.txt");
        if (selectedFiles.Any(f => f.ArchivePath.Equals("files/profile/installation-path.txt", StringComparison.OrdinalIgnoreCase))
            && File.Exists(installSettingFile))
        {
            conflicts.Add(new RestoreConflict("Caminho Base CS2", installSettingFile, "O caminho configurado da instalação V2 será restaurado para o valor do backup."));
        }

        bool canProceed = blocking.Count == 0 && selectedFiles.Count > 0 &&
            (!options.ImportAsNewInstance || conflicts.All(c => c.Kind is not ("ID" or "ID duplicado" or "Porta ocupada")));

        return new RestorePreview(
            verify,
            selectedFiles,
            affectedIds,
            blocking,
            conflicts,
            verify.Manifest.CredentialsRequiringReconfiguration,
            canProceed);
    }

    public async Task<RestoreResult> RestoreBackupAsync(
        string backupPath,
        RestoreOptions options,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        if (!isProfileModeActive())
            throw new InvalidOperationException("O restauro requer o Perfil V2 ativo (bloqueado no modo de demonstração).");

        if (orchestrator is not null && resolveInstallation() is { } inst && !string.IsNullOrWhiteSpace(inst.BaseDirectory))
        {
            return await orchestrator.ExecuteCoordinatedActionAsync(
                new MaintenanceOperationRequest(
                    MaintenanceOperationKind.Restore,
                    MaintenanceOperationOrigin.Manual,
                    $"Restauro: {Path.GetFileName(backupPath)}",
                    inst.BaseDirectory,
                    string.IsNullOrWhiteSpace(options.SingleInstanceId) ? [] : [options.SingleInstanceId!],
                    ForceAuthorization: true),
                async (_, ctx, ct) =>
                {
                    var res = await RestoreBackupInternalAsync(backupPath, options, progress, ctx, ct).ConfigureAwait(false);
                    bool ok = res.Succeeded;
                    return (res, new MaintenanceHandlerResult(
                        ok,
                        res.Message,
                        RollbackSucceeded: res.RolledBack,
                        RollbackDetail: res.RolledBack ? res.Message : null));
                },
                token).ConfigureAwait(false);
        }

        return await RestoreBackupInternalAsync(backupPath, options, progress, null, token).ConfigureAwait(false);
    }

    private async Task<RestoreResult> RestoreBackupInternalAsync(
        string backupPath,
        RestoreOptions options,
        IProgress<string>? progress,
        MaintenanceExecutionContext? maintenanceCtx,
        CancellationToken token)
    {
        if (!await operationGate.WaitAsync(0, token))
            throw new InvalidOperationException("Já existe uma operação de backup ou restauro em curso.");

        DateTimeOffset started = timeProvider.GetUtcNow();
        string fullBackupPath = Path.GetFullPath(backupPath);
        string stagingDir = Path.Combine(Path.GetTempPath(), "cs2v2-restore-stage-" + Guid.NewGuid().ToString("N"));
        string rollbackDir = Path.Combine(Path.GetTempPath(), "cs2v2-restore-rb-" + Guid.NewGuid().ToString("N"));
        string? recoveryPointPath = null;
        var backupSnapshots = new List<(string DestPath, string? SavedBackupPath, bool Existed)>();
        var restoredPaths = new List<string>();
        bool rolledBack = false;

        try
        {
            progress?.Report("A validar integridade e pré-condições de restauro…");
            var verify = await VerifyBackupCoreAsync(fullBackupPath, updateIndex: true, token);
            if (verify.State != BackupIntegrityState.Verified || verify.Manifest is null)
                throw new InvalidDataException($"Backup inválido ou corrompido: {verify.Summary}");

            var manifest = verify.Manifest;
            var selectedFiles = FilterManifestFiles(manifest, options);
            if (selectedFiles.Count == 0)
                throw new InvalidOperationException("Nenhum ficheiro selecionado para restaurar.");

            var affectedIds = ResolveAffectedInstanceIds(manifest, selectedFiles, options);
            bool touchesInstallFiles = selectedFiles.Any(f =>
                f.ArchivePath.StartsWith("files/install/", StringComparison.OrdinalIgnoreCase));
            var installation = resolveInstallation();
            if (touchesInstallFiles && installation is null)
                throw new IOException("Base CS2 V2 não configurada para restaurar ficheiros da instalação.");

            // Check active instances
            if (lifecycle is not null)
            {
                bool touchesShared = selectedFiles.Any(f =>
                    (f.Component == BackupComponents.Extensions && f.ArchivePath.StartsWith("files/install/cs2-base/game/csgo/addons/", StringComparison.OrdinalIgnoreCase))
                    || f.Component == BackupComponents.ServerCfgs);
                var idsToCheck = new HashSet<string>(affectedIds, StringComparer.Ordinal);
                if (touchesShared)
                {
                    var cur = await TryLoadCurrentInstancesAsync(token);
                    foreach (var n in (cur?["instances"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        if (n["id"]?.GetValue<string>() is string cid) idsToCheck.Add(cid);
                    }
                }
                foreach (string id in idsToCheck)
                {
                    var snap = lifecycle.GetSnapshot(id);
                    if (snap.State is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated
                        or InstanceLifecycleState.Ready or InstanceLifecycleState.Stopping or InstanceLifecycleState.ExternalConflict)
                    {
                        throw new InvalidOperationException($"Pare a instância '{id}' ({snap.State}) antes de restaurar.");
                    }
                }
            }

            // Pre-restore automatic recovery point (before acquiring maintenance lock on staging)
            if (options.CreateRecoveryPointBeforeRestore)
            {
                progress?.Report("A criar ponto de recuperação pré-restauro…");
                var settings = await metadataStore.LoadSettingsAsync(token);
                if (settings.AutoRecoveryPointsEnabled)
                {
                    var rp = await CreateBackupCoreAsync(new CreateBackupRequest(
                        "Ponto-Pré-restauro",
                        $"Ponto automático antes de restaurar '{manifest.Name}'",
                        BackupMode.Custom,
                        BackupComponents.DefaultFull & ~BackupComponents.LogsAndHistory,
                        BackupPortabilityMode.LocalProtected,
                        null,
                        settings.StorageDirectory,
                        null,
                        IsProtected: false,
                        IsRecoveryPoint: true,
                        RecoveryTrigger: "Pré-restauro"), null, token);
                    recoveryPointPath = rp.FilePath;
                }
            }

            FileStream? maintenanceLock = touchesInstallFiles ? installation!.AcquireMaintenance() : null;
            long maxExtractedBytes = ResolveEffectiveMaxExtractedBytes(await metadataStore.LoadSettingsAsync(token));
            await using (maintenanceLock)
            {
                progress?.Report("A extrair ficheiros com verificação de segurança…");
                await using (var fs = File.OpenRead(fullBackupPath))
                    ArchiveSecurity.ExtractZipSafely(fs, stagingDir, maxExtractedBytes, MaxBackupEntries, token);

                Directory.CreateDirectory(rollbackDir);
                var credAlerts = new List<string>(manifest.CredentialsRequiringReconfiguration);

                // Optional decrypt of portable encrypted vault
                Dictionary<string, PortableCredentialEntry>? decryptedCreds = null;
                string encVaultPath = Path.Combine(stagingDir, "credentials.enc");
                if (manifest.Portability == BackupPortabilityMode.PortableEncryptedCredentials && File.Exists(encVaultPath))
                {
                    byte[] encBytes = await File.ReadAllBytesAsync(encVaultPath, token);
                    byte[] plainJson = BackupCrypto.DecryptWithPassphrase(encBytes, options.Passphrase);
                    var credList = JsonSerializer.Deserialize<List<PortableCredentialEntry>>(plainJson) ?? [];
                    decryptedCreds = credList.ToDictionary(c => c.InstanceId, StringComparer.Ordinal);
                    credAlerts.Clear();
                }

                try
                {
                    // Check destination free space
                    long neededBytes = selectedFiles.Sum(f => f.SizeBytes);
                    if (freeSpaceProvider(profileDirectory) < neededBytes)
                        throw new IOException("Espaço em disco insuficiente para concluir o restauro.");

                    progress?.Report("A aplicar alterações de forma transacional…");

                    foreach (var fileEntry in selectedFiles)
                    {
                        token.ThrowIfCancellationRequested();
                        string stagedFile = Path.Combine(stagingDir, fileEntry.ArchivePath.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(stagedFile)) continue;

                        if (fileEntry.ArchivePath.Equals("files/profile/instances.json", StringComparison.OrdinalIgnoreCase))
                        {
                            string destPath = Path.Combine(profileDirectory, "instances.json");
                            await SnapshotForRollbackAsync(destPath, rollbackDir, backupSnapshots, token);

                            byte[] raw = await File.ReadAllBytesAsync(stagedFile, token);
                            byte[] decoded = TryDecodeProfileBytesStrict(raw, manifest.Portability);
                            var importedDoc = JsonNode.Parse(decoded) as JsonObject ?? throw new InvalidDataException("instances.json do backup é inválido.");

                            var finalDoc = BuildRestoredInstancesDocument(
                                await TryLoadCurrentInstancesAsync(token),
                                importedDoc,
                                manifest,
                                options,
                                decryptedCreds,
                                credAlerts);

                            ProfileStore.Validate(finalDoc);
                            Directory.CreateDirectory(profileDirectory);
                            byte[] reencoded = ProfileProtection.Encode(Encoding.UTF8.GetBytes(finalDoc.ToJsonString(JsonOptions)));
                            await File.WriteAllBytesAsync(destPath, reencoded, token);
                            restoredPaths.Add(destPath);

                            // If encrypted portable also has RCON secrets, write .rcon.protected under current user's DPAPI
                            if (decryptedCreds is not null && installation is not null)
                            {
                                foreach (var cred in decryptedCreds.Values)
                                {
                                    if (string.IsNullOrEmpty(cred.RconPassword)) continue;
                                    string targetId = options.ImportAsNewInstance && !string.IsNullOrWhiteSpace(options.NewInstanceId)
                                        ? options.NewInstanceId.Trim()
                                        : cred.InstanceId;
                                    if (affectedIds.Count > 0 && !affectedIds.Contains(cred.InstanceId, StringComparer.OrdinalIgnoreCase) && !options.ImportAsNewInstance)
                                        continue;

                                    string rconDest = ServerConfigGenerator.GetProtectedRconPath(installation.Root, targetId);
                                    await SnapshotForRollbackAsync(rconDest, rollbackDir, backupSnapshots, token);
                                    Directory.CreateDirectory(Path.GetDirectoryName(rconDest)!);
                                    byte[] dpapi = OperatingSystem.IsWindows()
                                        ? ProfileProtection.Encode(Encoding.UTF8.GetBytes(cred.RconPassword))
                                        : Encoding.UTF8.GetBytes(cred.RconPassword);
                                    await File.WriteAllBytesAsync(rconDest, dpapi, token);
                                    restoredPaths.Add(rconDest);
                                }
                            }
                            continue;
                        }

                        if (fileEntry.ArchivePath.Equals("files/profile/automations.json", StringComparison.OrdinalIgnoreCase))
                        {
                            string destPath = Path.Combine(profileDirectory, "automations.json");
                            await SnapshotForRollbackAsync(destPath, rollbackDir, backupSnapshots, token);

                            var loaded = JsonSerializer.Deserialize<AutomationStoreDocument>(await File.ReadAllTextAsync(stagedFile, token))
                                ?? new AutomationStoreDocument(1, [], [], []);
                            // Safety rule: imported scheduled tasks MUST start disabled until reviewed by the user!
                            var disabledTasks = loaded.Tasks
                                .Select(t => t with { IsEnabled = false, NextRunUtc = null })
                                .ToArray();
                            var safeDoc = loaded with { SchemaVersion = 1, Tasks = disabledTasks };
                            Directory.CreateDirectory(profileDirectory);
                            await File.WriteAllTextAsync(destPath, JsonSerializer.Serialize(safeDoc, JsonOptions), new UTF8Encoding(false), token);
                            restoredPaths.Add(destPath);
                            continue;
                        }

                        if (fileEntry.ArchivePath.Equals("files/install/plugins-metadata.json", StringComparison.OrdinalIgnoreCase) && installation is not null)
                        {
                            string destPath = Path.Combine(installation.Root, "plugins-metadata.json");
                            await SnapshotForRollbackAsync(destPath, rollbackDir, backupSnapshots, token);

                            var importedNodes = JsonNode.Parse(await File.ReadAllTextAsync(stagedFile, token)) as JsonArray ?? [];
                            var existingNodes = File.Exists(destPath)
                                ? (JsonNode.Parse(await File.ReadAllTextAsync(destPath, token)) as JsonArray ?? [])
                                : [];

                            if (!string.IsNullOrWhiteSpace(options.SingleInstanceId) || options.ImportAsNewInstance)
                            {
                                var merged = existingNodes
                                    .OfType<JsonObject>()
                                    .ToDictionary(n => n["Id"]?.GetValue<string>() ?? "", n => (JsonNode)n.DeepClone(), StringComparer.OrdinalIgnoreCase);

                                string? targetInst = options.ImportAsNewInstance && !string.IsNullOrWhiteSpace(options.NewInstanceId)
                                    ? options.NewInstanceId.Trim()
                                    : options.SingleInstanceId?.Trim();

                                foreach (var node in importedNodes.OfType<JsonObject>())
                                {
                                    var clone = (JsonObject)node.DeepClone();
                                    string? nodeInst = clone["TargetInstanceId"]?.GetValue<string>();
                                    string? nodeId = clone["Id"]?.GetValue<string>();
                                    if (string.IsNullOrWhiteSpace(nodeId)) continue;

                                    if (options.ImportAsNewInstance && !string.IsNullOrWhiteSpace(targetInst) && !string.IsNullOrWhiteSpace(nodeInst))
                                    {
                                        if (!string.IsNullOrWhiteSpace(options.SingleInstanceId) &&
                                            !string.Equals(nodeInst, options.SingleInstanceId.Trim(), StringComparison.OrdinalIgnoreCase))
                                            continue;
                                        string pName = clone["Name"]?.GetValue<string>() ?? "";
                                        string newId = PluginManagerService.BuildPluginId(pName, PluginScopeKind.PerInstance, targetInst);
                                        clone["Id"] = newId;
                                        clone["TargetInstanceId"] = targetInst;
                                        merged[newId] = clone;
                                    }
                                    else if (string.IsNullOrWhiteSpace(nodeInst) || string.IsNullOrWhiteSpace(targetInst) ||
                                             string.Equals(nodeInst, targetInst, StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (!options.ForceOverwriteExisting && merged.ContainsKey(nodeId))
                                            continue;
                                        merged[nodeId] = clone;
                                    }
                                }

                                Directory.CreateDirectory(installation.Root);
                                var outArr = new JsonArray(merged.Values.ToArray());
                                await File.WriteAllTextAsync(destPath, outArr.ToJsonString(JsonOptions), new UTF8Encoding(false), token);
                            }
                            else
                            {
                                Directory.CreateDirectory(installation.Root);
                                File.Copy(stagedFile, destPath, true);
                            }

                            restoredPaths.Add(destPath);
                            continue;
                        }

                        string? mappedDest = MapArchivePathToDestination(fileEntry.ArchivePath, profileDirectory, installation?.Root, options);
                        if (mappedDest is null) continue;

                        if (!options.ForceOverwriteExisting && File.Exists(mappedDest))
                            continue;

                        ArchiveSecurity.EnsureNoReparsePoints(Path.GetDirectoryName(mappedDest)!);
                        await SnapshotForRollbackAsync(mappedDest, rollbackDir, backupSnapshots, token);
                        Directory.CreateDirectory(Path.GetDirectoryName(mappedDest)!);
                        File.Copy(stagedFile, mappedDest, true);
                        File.SetLastWriteTimeUtc(mappedDest, timeProvider.GetUtcNow().UtcDateTime);
                        restoredPaths.Add(mappedDest);
                    }

                    onBeforeCommitForTest?.Invoke();

                    var distinctAlerts = credAlerts.Distinct(StringComparer.Ordinal).ToArray();
                    string okMsg = $"Restauro concluído ({restoredPaths.Count} ficheiro(s)). Nenhuma instância foi iniciada automaticamente.";
                    await metadataStore.AppendHistoryAsync(new BackupHistoryEntry(
                        Guid.NewGuid().ToString("N"), started, timeProvider.GetUtcNow(),
                        "Restauro", manifest.Name, "Concluída",
                        neededBytes, okMsg), CancellationToken.None);

                    progress?.Report(okMsg);
                    return new RestoreResult(true, false, recoveryPointPath, restoredPaths, distinctAlerts, okMsg);
                }
                catch (Exception ex)
                {
                    rolledBack = true;
                    RollbackFiles(backupSnapshots);
                    string failMsg = ex is OperationCanceledException
                        ? "Restauro cancelado; estado anterior reposto por rollback."
                        : $"Restauro falhou ({ex.Message}); estado anterior reposto por rollback.";
                    await metadataStore.AppendHistoryAsync(new BackupHistoryEntry(
                        Guid.NewGuid().ToString("N"), started, timeProvider.GetUtcNow(),
                        "Rollback de restauro", manifest.Name, "Revertida",
                        0, failMsg), CancellationToken.None);

                    if (ex is UnauthorizedAccessException or OperationCanceledException or InvalidDataException or InvalidOperationException or IOException)
                        throw;
                    throw new IOException(failMsg, ex);
                }
            }
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
            TryDeleteDirectory(rollbackDir);
            if (rolledBack) progress?.Report("Alterações revertidas com segurança.");
            operationGate.Release();
        }
    }

    public async Task<BackupCatalogEntry?> SetProtectedAsync(string backupId, bool isProtected, CancellationToken token = default)
    {
        if (!await operationGate.WaitAsync(0, token))
            throw new InvalidOperationException("Já existe uma operação de backup ou restauro em curso.");
        try
        {
            var list = (await metadataStore.LoadIndexAsync(token)).ToList();
            int idx = list.FindIndex(b => b.Id == backupId);
            if (idx < 0) return null;
            list[idx] = list[idx] with { IsProtected = isProtected };
            await metadataStore.SaveIndexAsync(list, token);
            return list[idx];
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task<bool> DeleteBackupAsync(string backupId, bool allowProtected = false, CancellationToken token = default)
    {
        if (!await operationGate.WaitAsync(0, token))
            throw new InvalidOperationException("Já existe uma operação de backup ou restauro em curso.");
        try
        {
            var list = (await metadataStore.LoadIndexAsync(token)).ToList();
            int idx = list.FindIndex(b => b.Id == backupId);
            if (idx < 0) return false;
            var target = list[idx];
            if (target.IsProtected && !allowProtected)
                throw new InvalidOperationException("Este backup está marcado como protegido contra remoção.");

            TryDeleteFile(target.FilePath);
            list.RemoveAt(idx);
            await metadataStore.SaveIndexAsync(list, token);
            await metadataStore.AppendHistoryAsync(new BackupHistoryEntry(
                Guid.NewGuid().ToString("N"), timeProvider.GetUtcNow(), timeProvider.GetUtcNow(),
                "Remoção", target.Name, "Concluída", target.ArchiveSizeBytes, $"Backup '{target.Name}' removido."), CancellationToken.None);
            return true;
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task<int> ApplyRetentionAsync(CancellationToken token = default)
    {
        if (!await operationGate.WaitAsync(0, token))
            return 0;
        try
        {
            return await ApplyRetentionCoreAsync(token);
        }
        finally
        {
            operationGate.Release();
        }
    }

    private async Task<BackupCatalogEntry> CreateBackupCoreAsync(
        CreateBackupRequest request,
        IProgress<string>? progress,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("Indique um nome para o backup.");
        if (request.Mode == BackupMode.SingleInstance && string.IsNullOrWhiteSpace(request.TargetInstanceId))
            throw new ArgumentException("Selecione a instância alvo para backup individual.");

        DateTimeOffset started = timeProvider.GetUtcNow();
        var settings = await metadataStore.LoadSettingsAsync(token);
        string destDir = Path.GetFullPath(string.IsNullOrWhiteSpace(request.DestinationDirectory) ? settings.StorageDirectory : request.DestinationDirectory);
        ValidateStorageDirectory(destDir);
        Directory.CreateDirectory(destDir);

        string id = Guid.NewGuid().ToString("N")[..12];
        string safeName = SafeFileNameRegex().Replace(request.Name.Trim(), "-").Trim('-');
        if (safeName.Length == 0) safeName = "backup";
        if (safeName.Length > 40) safeName = safeName[..40];

        string fileName = $"{started.UtcDateTime:yyyyMMdd-HHmmss}-{safeName}-{id[..6]}.zip";
        string finalPath = Path.Combine(destDir, fileName);
        string tmpZip = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            long maxExtractedBytes = ResolveEffectiveMaxExtractedBytes(settings);
            progress?.Report("A recolher ficheiros selecionados…");
            var collected = await CollectBackupPayloadAsync(request, token);
            if (collected.Payload.Count == 0)
                throw new InvalidOperationException("Não foram encontrados ficheiros nos componentes selecionados.");

            long totalUncompressed = collected.Payload.Sum(p => p.Length) + (collected.EncryptedVault?.Length ?? 0);
            if (totalUncompressed > maxExtractedBytes)
                throw new InvalidDataException($"O conteúdo selecionado ({totalUncompressed / (1024 * 1024)} MiB) excede o limite de segurança configurado ({maxExtractedBytes / (1024 * 1024)} MiB).");
            if (freeSpaceProvider(destDir) < totalUncompressed + DiskBufferBytes)
                throw new IOException("Espaço em disco insuficiente no diretório de destino.");

            progress?.Report($"A gravar arquivo ZIP ({collected.Payload.Count} ficheiros)…");
            var manifestEntries = new List<BackupFileEntry>(collected.Payload.Count);

            await using (var fs = new FileStream(tmpZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var item in collected.Payload)
                {
                    token.ThrowIfCancellationRequested();
                    manifestEntries.Add(await WritePayloadSourceAsync(zip, item, token).ConfigureAwait(false));
                }

                if (collected.EncryptedVault is not null)
                {
                    var encEntry = zip.CreateEntry("credentials.enc", CompressionLevel.NoCompression);
                    await using var zs = encEntry.Open();
                    await zs.WriteAsync(collected.EncryptedVault, token);
                }

                var manifest = new BackupManifest(
                    id,
                    request.Name.Trim(),
                    request.Description?.Trim() ?? "",
                    started,
                    ManagerVersion,
                    CurrentFormatVersion,
                    request.Mode,
                    request.Portability,
                    request.Components,
                    collected.InstanceIds,
                    request.IsRecoveryPoint,
                    request.RecoveryTrigger,
                    totalUncompressed,
                    manifestEntries,
                    collected.CredentialsNotice);

                byte[] manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, JsonOptions));
                var me = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                await using var ms = me.Open();
                await ms.WriteAsync(manifestBytes, token);
            }

            File.Move(tmpZip, finalPath, true);
            long archiveSize = new FileInfo(finalPath).Length;

            progress?.Report("A verificar integridade SHA-256 do backup criado…");
            var verify = await VerifyBackupCoreAsync(finalPath, updateIndex: false, token);
            if (verify.State != BackupIntegrityState.Verified || verify.Manifest is null)
                throw new InvalidDataException($"Falha na verificação pós-criação: {verify.Summary}");

            var entry = new BackupCatalogEntry(
                id,
                finalPath,
                request.Name.Trim(),
                request.Description?.Trim() ?? "",
                started,
                request.Mode,
                request.Portability,
                request.Components,
                collected.InstanceIds,
                archiveSize,
                request.IsProtected,
                request.IsRecoveryPoint,
                request.RecoveryTrigger,
                verify.State,
                timeProvider.GetUtcNow(),
                verify.Summary);

            var index = (await metadataStore.LoadIndexAsync(token)).ToList();
            index.Add(entry);
            await metadataStore.SaveIndexAsync(index, token);

            await metadataStore.AppendHistoryAsync(new BackupHistoryEntry(
                Guid.NewGuid().ToString("N"),
                started,
                timeProvider.GetUtcNow(),
                request.IsRecoveryPoint ? $"Ponto de recuperação ({request.RecoveryTrigger})" : "Criação de backup",
                entry.Name,
                "Concluída",
                archiveSize,
                $"{collected.Payload.Count} ficheiro(s), verificado ({verify.Summary})."), CancellationToken.None);

            progress?.Report($"Backup '{entry.Name}' criado e verificado ({archiveSize / 1024.0:0.0} KiB).");
            return entry;
        }
        catch (Exception ex)
        {
            string status = ex is OperationCanceledException ? "Cancelada" : "Falha";
            await metadataStore.AppendHistoryAsync(new BackupHistoryEntry(
                Guid.NewGuid().ToString("N"),
                started,
                timeProvider.GetUtcNow(),
                request.IsRecoveryPoint ? "Ponto de recuperação" : "Criação de backup",
                request.Name.Trim(),
                status,
                0,
                ex.Message), CancellationToken.None);
            throw;
        }
        finally
        {
            if (File.Exists(tmpZip)) TryDeleteFile(tmpZip);
        }
    }

    private sealed record BackupPayloadSource(
        string ArchivePath,
        BackupComponents Component,
        string? SourceFilePath,
        byte[]? InMemoryBytes,
        long Length);

    private sealed record CollectedPayloadResult(
        List<BackupPayloadSource> Payload,
        List<string> InstanceIds,
        List<string> CredentialsNotice,
        byte[]? EncryptedVault);

    private async Task<CollectedPayloadResult> CollectBackupPayloadAsync(CreateBackupRequest request, CancellationToken token)
    {
        var payload = new List<BackupPayloadSource>();
        var instanceIds = new HashSet<string>(StringComparer.Ordinal);
        var credNotice = new List<string>();
        var portableCreds = new List<PortableCredentialEntry>();

        string? singleId = request.Mode == BackupMode.SingleInstance ? request.TargetInstanceId?.Trim() : null;
        var comps = request.Components;
        var installation = resolveInstallation();
        bool portable = request.Portability != BackupPortabilityMode.LocalProtected;

        if (comps.HasFlag(BackupComponents.ManagerSettings))
        {
            await TryAddFileAsync(Path.Combine(profileDirectory, "installation-path.txt"), "files/profile/installation-path.txt", BackupComponents.ManagerSettings, payload, token);
            await TryAddFileAsync(Path.Combine(profileDirectory, "backup-settings.json"), "files/profile/backup-settings.json", BackupComponents.ManagerSettings, payload, token);
        }

        if (comps.HasFlag(BackupComponents.Instances))
        {
            string instancesPath = Path.Combine(profileDirectory, "instances.json");
            if (File.Exists(instancesPath))
            {
                byte[] raw = await File.ReadAllBytesAsync(instancesPath, token);
                byte[] decoded = TryDecodeProfileBytes(raw);
                var doc = JsonNode.Parse(decoded) as JsonObject ?? throw new InvalidDataException("instances.json inválido.");

                if (doc["instances"] is JsonArray arr)
                {
                    if (!string.IsNullOrEmpty(singleId))
                    {
                        var filtered = new JsonArray(arr.OfType<JsonObject>()
                            .Where(x => string.Equals(x["id"]?.GetValue<string>(), singleId, StringComparison.OrdinalIgnoreCase))
                            .Select(x => (JsonNode)x.DeepClone())
                            .ToArray());
                        if (filtered.Count == 0)
                            throw new InvalidOperationException($"Instância '{singleId}' não encontrada no perfil V2.");
                        doc["instances"] = filtered;
                    }

                    foreach (var n in ((JsonArray)doc["instances"]!).OfType<JsonObject>())
                    {
                        string id = n["id"]?.GetValue<string>() ?? "";
                        if (!string.IsNullOrEmpty(id)) instanceIds.Add(id);

                        string? pw = (n["config"] as JsonObject)?["password"]?.GetValue<string>();
                        string? rconPw = installation is not null ? await TryReadProtectedRconSecretAsync(installation.Root, id, token) : null;
                        if (!string.IsNullOrEmpty(pw) || !string.IsNullOrEmpty(rconPw))
                            portableCreds.Add(new PortableCredentialEntry(id, pw, rconPw));
                    }
                }

                if (!portable)
                {
                    byte[] encoded = string.IsNullOrEmpty(singleId)
                        ? raw
                        : ProfileProtection.Encode(Encoding.UTF8.GetBytes(doc.ToJsonString(JsonOptions)));
                    AddMemoryPayload(payload, "files/profile/instances.json", BackupComponents.Instances, encoded);

                    if (installation is not null)
                    {
                        foreach (string id in instanceIds)
                        {
                            string rconPath = ServerConfigGenerator.GetProtectedRconPath(installation.Root, id);
                            await TryAddFileAsync(rconPath, $"files/install/instances/{id}/.rcon.protected", BackupComponents.Instances, payload, token);
                        }
                    }
                }
                else
                {
                    var stripped = BackupCrypto.StripPasswordsFromInstancesDocument(doc, out var strippedList);
                    credNotice.AddRange(strippedList);
                    if (request.Portability == BackupPortabilityMode.PortableNoCredentials)
                    {
                        foreach (string id in instanceIds)
                        {
                            if (portableCreds.Any(c => c.InstanceId == id && !string.IsNullOrEmpty(c.RconPassword)))
                                credNotice.Add($"{id}: palavra-passe RCON excluída na exportação portátil");
                        }
                    }
                    AddMemoryPayload(payload, "files/profile/instances.json", BackupComponents.Instances, Encoding.UTF8.GetBytes(stripped.ToJsonString(JsonOptions)));
                }
            }
        }

        if (comps.HasFlag(BackupComponents.ServerCfgs) && installation is not null)
        {
            string cfgDir = Path.Combine(installation.BaseDirectory, "game", "csgo", "cfg");
            if (Directory.Exists(cfgDir))
            {
                foreach (string cfgFile in Directory.EnumerateFiles(cfgDir, "*.cfg", SearchOption.TopDirectoryOnly))
                {
                    token.ThrowIfCancellationRequested();
                    string fileName = Path.GetFileName(cfgFile);
                    if (!string.IsNullOrEmpty(singleId))
                    {
                        if (!string.Equals(fileName, ServerConfigGenerator.GetConfigFileName(singleId), StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    else
                    {
                        // Exclude stock Valve autoexec/default valve cfg bloat only when desired; include server/gamemode/custom cfgs <= 2 MiB
                        if (new FileInfo(cfgFile).Length > 2 * 1024 * 1024) continue;
                    }

                    if (!portable)
                    {
                        AddFilePayload(payload, $"files/install/cs2-base/game/csgo/cfg/{fileName}", BackupComponents.ServerCfgs, cfgFile);
                    }
                    else
                    {
                        string clean = BackupCrypto.SanitizeCfgForPortableExport(await ReadTextSharedAsync(cfgFile, token).ConfigureAwait(false));
                        AddMemoryPayload(payload, $"files/install/cs2-base/game/csgo/cfg/{fileName}", BackupComponents.ServerCfgs, Encoding.UTF8.GetBytes(clean));
                    }
                }
            }
        }

        if (comps.HasFlag(BackupComponents.Extensions) && installation is not null)
        {
            string csgoDir = Path.Combine(installation.BaseDirectory, "game", "csgo");
            string addonsDir = Path.Combine(csgoDir, "addons");
            if (Directory.Exists(addonsDir))
            {
                ArchiveSecurity.EnsureNoReparsePoints(addonsDir);
                string fullAddons = Path.GetFullPath(addonsDir);
                foreach (string file in EnumerateRealFilesSkippingReparseAndRuntime(fullAddons, InstancePluginRuntimeMaterializer.RuntimeInstancesFolderName))
                {
                    token.ThrowIfCancellationRequested();
                    if (file.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)) continue;
                    string rel = Path.GetRelativePath(fullAddons, file).Replace('\\', '/');
                    string archivePath = $"files/install/cs2-base/game/csgo/addons/{rel}";
                    if (portable && IsPortableSanitizableConfig(file))
                    {
                        string rawText = await ReadTextSharedAsync(file, token).ConfigureAwait(false);
                        string clean = BackupCrypto.SanitizePluginConfigForPortableExport(rawText, Path.GetExtension(file), out bool redacted);
                        if (redacted)
                            credNotice.Add($"{archivePath}: segredos removidos na exportação portátil");
                        AddMemoryPayload(payload, archivePath, BackupComponents.Extensions, Encoding.UTF8.GetBytes(clean));
                    }
                    else
                    {
                        AddFilePayload(payload, archivePath, BackupComponents.Extensions, file);
                    }
                }
            }

            // Include independent per-instance plugin stores (all instances in full backup, or singleId in single-instance backup)
            string instancesDirForPlugins = Path.Combine(installation.Root, "instances");
            if (Directory.Exists(instancesDirForPlugins))
            {
                foreach (string instDir in Directory.EnumerateDirectories(instancesDirForPlugins))
                {
                    string instId = Path.GetFileName(instDir);
                    if (!string.IsNullOrEmpty(singleId) && !string.Equals(instId, singleId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string storeDir = Path.Combine(instDir, "plugins-store");
                    if (!Directory.Exists(storeDir)) continue;
                    string fullStore = Path.GetFullPath(storeDir);
                    foreach (string file in EnumerateRealFilesSkippingReparseAndRuntime(fullStore, null))
                    {
                        token.ThrowIfCancellationRequested();
                        string rel = Path.GetRelativePath(fullStore, file).Replace('\\', '/');
                        string archivePath = $"files/install/instances/{instId}/plugins-store/{rel}";
                        if (portable && IsPortableSanitizableConfig(file))
                        {
                            string rawText = await ReadTextSharedAsync(file, token).ConfigureAwait(false);
                            string clean = BackupCrypto.SanitizePluginConfigForPortableExport(rawText, Path.GetExtension(file), out bool redacted);
                            if (redacted)
                                credNotice.Add($"{archivePath}: segredos removidos na exportação portátil");
                            AddMemoryPayload(payload, archivePath, BackupComponents.Extensions, Encoding.UTF8.GetBytes(clean));
                        }
                        else
                        {
                            AddFilePayload(payload, archivePath, BackupComponents.Extensions, file);
                        }
                    }
                }
            }

            await TryAddFileAsync(Path.Combine(csgoDir, "gameinfo.gi"), "files/install/cs2-base/game/csgo/gameinfo.gi", BackupComponents.Extensions, payload, token);
            await TryAddFileAsync(Path.Combine(installation.Root, "extensions-state.json"), "files/install/extensions-state.json", BackupComponents.Extensions, payload, token);

            string metaPath = Path.Combine(installation.Root, "plugins-metadata.json");
            if (File.Exists(metaPath))
            {
                if (!string.IsNullOrEmpty(singleId))
                {
                    try
                    {
                        var metaArr = JsonNode.Parse(await File.ReadAllTextAsync(metaPath, token)) as JsonArray ?? [];
                        var filtered = new JsonArray(metaArr.OfType<JsonObject>()
                            .Where(o =>
                            {
                                string? targetInst = o["TargetInstanceId"]?.GetValue<string>();
                                return string.IsNullOrWhiteSpace(targetInst)
                                    || string.Equals(targetInst, singleId, StringComparison.OrdinalIgnoreCase);
                            })
                            .Select(o => (JsonNode)o.DeepClone())
                            .ToArray());
                        AddMemoryPayload(payload, "files/install/plugins-metadata.json", BackupComponents.Extensions,
                            Encoding.UTF8.GetBytes(filtered.ToJsonString(JsonOptions)));
                    }
                    catch
                    {
                        await TryAddFileAsync(metaPath, "files/install/plugins-metadata.json", BackupComponents.Extensions, payload, token);
                    }
                }
                else
                {
                    await TryAddFileAsync(metaPath, "files/install/plugins-metadata.json", BackupComponents.Extensions, payload, token);
                }
            }
        }

        if (comps.HasFlag(BackupComponents.MapsAndRotations))
        {
            string rotPath = Path.Combine(profileDirectory, "rotations.json");
            if (File.Exists(rotPath))
            {
                if (!string.IsNullOrEmpty(singleId))
                {
                    try
                    {
                        var all = JsonSerializer.Deserialize<Dictionary<string, InstanceMapRotation>>(await File.ReadAllTextAsync(rotPath, token));
                        if (all is not null && all.TryGetValue(singleId, out var one))
                        {
                            var filtered = new Dictionary<string, InstanceMapRotation>(StringComparer.Ordinal) { [singleId] = one };
                            AddMemoryPayload(payload, "files/profile/rotations.json", BackupComponents.MapsAndRotations,
                                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(filtered, JsonOptions)));
                        }
                    }
                    catch { }
                }
                else
                {
                    await TryAddFileAsync(rotPath, "files/profile/rotations.json", BackupComponents.MapsAndRotations, payload, token);
                }
            }

            if (installation is not null)
                await TryAddFileAsync(Path.Combine(installation.Root, "workshop-library.json"), "files/install/workshop-library.json", BackupComponents.MapsAndRotations, payload, token);
        }

        if (comps.HasFlag(BackupComponents.Automations))
        {
            string autoPath = Path.Combine(profileDirectory, "automations.json");
            if (File.Exists(autoPath))
            {
                if (!string.IsNullOrEmpty(singleId))
                {
                    try
                    {
                        var doc = JsonSerializer.Deserialize<AutomationStoreDocument>(await File.ReadAllTextAsync(autoPath, token));
                        if (doc is not null)
                        {
                            var filtered = doc with
                            {
                                Tasks = doc.Tasks.Where(t => t.TargetInstanceIds.Contains(singleId, StringComparer.OrdinalIgnoreCase)).ToArray(),
                                RecoveryPolicies = doc.RecoveryPolicies.Where(p => string.Equals(p.InstanceId, singleId, StringComparison.OrdinalIgnoreCase)).ToArray(),
                                History = doc.History.Where(h => h.TargetLabel.Contains(singleId, StringComparison.OrdinalIgnoreCase)).TakeLast(100).ToArray()
                            };
                            string rawAuto = JsonSerializer.Serialize(filtered, JsonOptions);
                            string finalAuto = portable ? BackupCrypto.SanitizeLogOrHistoryForPortableExport(rawAuto) : rawAuto;
                            AddMemoryPayload(payload, "files/profile/automations.json", BackupComponents.Automations, Encoding.UTF8.GetBytes(finalAuto));
                        }
                    }
                    catch { }
                }
                else if (portable)
                {
                    string rawAuto = await ReadTextSharedAsync(autoPath, token).ConfigureAwait(false);
                    AddMemoryPayload(payload, "files/profile/automations.json", BackupComponents.Automations,
                        Encoding.UTF8.GetBytes(BackupCrypto.SanitizeLogOrHistoryForPortableExport(rawAuto)));
                }
                else
                {
                    await TryAddFileAsync(autoPath, "files/profile/automations.json", BackupComponents.Automations, payload, token);
                }
            }
        }

        if (comps.HasFlag(BackupComponents.LogsAndHistory))
        {
            await TryAddTextOrFileAsync(Path.Combine(profileDirectory, "backup-history.json"), "files/profile/backup-history.json", BackupComponents.LogsAndHistory, payload, portable, token);
            if (installation is not null)
            {
                await TryAddTextOrFileAsync(Path.Combine(installation.Root, "history.json"), "files/install/history.json", BackupComponents.LogsAndHistory, payload, portable, token);
                await TryAddTextOrFileAsync(Path.Combine(installation.Root, "extensions-history.json"), "files/install/extensions-history.json", BackupComponents.LogsAndHistory, payload, portable, token);

                string instancesDir = Path.Combine(installation.Root, "instances");
                if (Directory.Exists(instancesDir))
                {
                    foreach (string dir in Directory.EnumerateDirectories(instancesDir))
                    {
                        string id = Path.GetFileName(dir);
                        if (!string.IsNullOrEmpty(singleId) && !string.Equals(id, singleId, StringComparison.OrdinalIgnoreCase))
                            continue;
                        string logsDir = Path.Combine(dir, "logs");
                        if (Directory.Exists(logsDir))
                        {
                            await AddDirectoryFilesAsync(logsDir, $"files/install/instances/{id}/logs", BackupComponents.LogsAndHistory, payload, _ => true, portable, token);
                        }
                    }
                }
            }
        }

        byte[]? encryptedVault = null;
        if (request.Portability == BackupPortabilityMode.PortableEncryptedCredentials)
        {
            encryptedVault = BackupCrypto.EncryptWithPassphrase(
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(portableCreds)), request.Passphrase);
            credNotice.Clear();
        }

        return new CollectedPayloadResult(
            payload,
            instanceIds.OrderBy(i => i, StringComparer.Ordinal).ToList(),
            credNotice.Distinct(StringComparer.Ordinal).ToList(),
            encryptedVault);
    }

    private async Task<BackupVerificationResult> VerifyBackupCoreAsync(
        string backupPath,
        bool updateIndex,
        CancellationToken token)
    {
        string full = Path.GetFullPath(backupPath);
        var errors = new List<string>();
        BackupManifest? manifest = null;
        BackupIntegrityState state;

        if (!File.Exists(full))
        {
            state = BackupIntegrityState.Corrupted;
            errors.Add("Ficheiro de backup não encontrado.");
        }
        else
        {
            long maxExtractedBytes = ResolveEffectiveMaxExtractedBytes(await metadataStore.LoadSettingsAsync(token));
            try
            {
                ArchiveSecurity.EnsureNoReparsePoints(full);
                await using var fs = File.OpenRead(full);
                using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

                if (archive.Entries.Count > MaxBackupEntries)
                    throw new InvalidDataException($"O arquivo excede o limite de {MaxBackupEntries} entradas.");

                long totalRead = 0;
                var entryMap = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);

                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string rawName = entry.FullName.Replace('\\', '/');
                    if (string.IsNullOrWhiteSpace(rawName) || rawName.Contains('\0'))
                        throw new InvalidDataException("Entrada ZIP com caminho inválido.");
                    int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                    if (unixMode == 0xA000)
                        throw new InvalidDataException($"Link simbólico proibido no arquivo: {rawName}");
                    if (Path.IsPathRooted(rawName) || rawName.Split('/').Contains("..", StringComparer.Ordinal))
                        throw new InvalidDataException($"Tentativa de path traversal detetada: {rawName}");
                    if (!rawName.EndsWith('/'))
                        entryMap[rawName] = entry;
                }

                if (!entryMap.TryGetValue("manifest.json", out var manifestEntry))
                    throw new InvalidDataException("Manifesto 'manifest.json' ausente no backup.");

                await using (var ms = manifestEntry.Open())
                    manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(ms, cancellationToken: token);

                if (manifest is null)
                    throw new InvalidDataException("Não foi possível ler o manifesto JSON.");

                if (manifest.FormatVersion < 1 || manifest.FormatVersion > CurrentFormatVersion)
                {
                    state = BackupIntegrityState.IncompatibleVersion;
                    errors.Add($"Versão do formato do backup ({manifest.FormatVersion}) incompatível com este gestor (máx. {CurrentFormatVersion}).");
                }
                else
                {
                    var expectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var mf in manifest.Files)
                    {
                        token.ThrowIfCancellationRequested();
                        expectedPaths.Add(mf.ArchivePath);
                        if (!entryMap.TryGetValue(mf.ArchivePath, out var ze))
                        {
                            errors.Add($"Ficheiro ausente no ZIP: {mf.ArchivePath}");
                            continue;
                        }

                        await using var zs = ze.Open();
                        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        byte[] buf = new byte[65536];
                        long len = 0;
                        int r;
                        while ((r = await zs.ReadAsync(buf, token)) > 0)
                        {
                            len += r;
                            totalRead += r;
                            if (totalRead > maxExtractedBytes)
                                throw new InvalidDataException("Tamanho descomprimido excede o limite de segurança.");
                            hasher.AppendData(buf, 0, r);
                        }
                        string actualSha = Convert.ToHexStringLower(hasher.GetHashAndReset());
                        if (len != mf.SizeBytes || !string.Equals(actualSha, mf.Sha256, StringComparison.OrdinalIgnoreCase))
                            errors.Add($"Hash SHA-256 inválido em {mf.ArchivePath}.");
                    }

                    foreach (string zipKey in entryMap.Keys)
                    {
                        if (zipKey.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
                            zipKey.Equals("credentials.enc", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!expectedPaths.Contains(zipKey))
                            errors.Add($"Ficheiro não declarado no manifesto detetado: {zipKey}");
                    }

                    if (manifest.Portability == BackupPortabilityMode.PortableEncryptedCredentials && !entryMap.ContainsKey("credentials.enc"))
                        errors.Add("Cofre de credenciais 'credentials.enc' ausente.");

                    state = errors.Count == 0 ? BackupIntegrityState.Verified : BackupIntegrityState.Corrupted;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException or UnauthorizedAccessException)
            {
                state = BackupIntegrityState.Corrupted;
                errors.Add(ex.Message);
            }
        }

        string summary = state == BackupIntegrityState.Verified
            ? $"Íntegro ({manifest!.Files.Count} ficheiros SHA-256 confirmados)"
            : string.Join(" | ", errors.Take(3));

        if (updateIndex)
        {
            var index = (await metadataStore.LoadIndexAsync(token)).ToList();
            int idx = index.FindIndex(b => string.Equals(b.FilePath, full, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                index[idx] = index[idx] with
                {
                    IntegrityState = state,
                    LastVerifiedUtc = timeProvider.GetUtcNow(),
                    LastVerificationMessage = summary
                };
                await metadataStore.SaveIndexAsync(index, token);
            }
        }

        return new BackupVerificationResult(state, manifest, errors, summary);
    }

    private async Task<int> ApplyRetentionCoreAsync(CancellationToken token)
    {
        var settings = await metadataStore.LoadSettingsAsync(token);
        var policy = settings.Retention;
        var index = (await metadataStore.LoadIndexAsync(token))
            .Where(e => File.Exists(e.FilePath))
            .OrderBy(e => e.CreatedAtUtc)
            .ToList();

        int intactCount = index.Count(e => e.IntegrityState != BackupIntegrityState.Corrupted && e.IntegrityState != BackupIntegrityState.IncompatibleVersion);
        string? latestIntactId = index
            .Where(e => e.IntegrityState != BackupIntegrityState.Corrupted && e.IntegrityState != BackupIntegrityState.IncompatibleVersion)
            .OrderByDescending(e => e.CreatedAtUtc)
            .FirstOrDefault()?.Id;
        int maxCount = policy.MaxCount is int mc ? Math.Max(1, mc) : int.MaxValue;
        long maxBytes = policy.MaxTotalBytes is long mb ? Math.Max(1, mb) : long.MaxValue;
        DateTimeOffset? ageCutoff = policy.MaxAgeDays is int md && md > 0
            ? timeProvider.GetUtcNow().AddDays(-md)
            : null;

        long totalBytes = index.Where(e => !e.IsProtected).Sum(e => e.ArchiveSizeBytes);
        int currentCount = index.Count(e => !e.IsProtected);
        var removed = new List<BackupCatalogEntry>();

        foreach (var candidate in index.ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (candidate.IsProtected) continue;

            bool isIntact = candidate.IntegrityState is not (BackupIntegrityState.Corrupted or BackupIntegrityState.IncompatibleVersion);
            if (isIntact && (intactCount <= 1 || candidate.Id == latestIntactId)) continue; // NEVER remove the last or newest intact backup available

            bool overCount = currentCount > maxCount;
            bool overAge = ageCutoff.HasValue && candidate.CreatedAtUtc < ageCutoff.Value;
            bool overBytes = totalBytes > maxBytes;
            if (!overCount && !overAge && !overBytes) continue;

            TryDeleteFile(candidate.FilePath);
            index.Remove(candidate);
            removed.Add(candidate);
            currentCount--;
            totalBytes -= candidate.ArchiveSizeBytes;
            if (isIntact) intactCount--;
        }

        if (removed.Count > 0)
        {
            await metadataStore.SaveIndexAsync(index, token);
            await metadataStore.AppendHistoryAsync(new BackupHistoryEntry(
                Guid.NewGuid().ToString("N"),
                timeProvider.GetUtcNow(),
                timeProvider.GetUtcNow(),
                "Retenção automática",
                "Política de retenção",
                "Concluída",
                removed.Sum(r => r.ArchiveSizeBytes),
                $"{removed.Count} backup(s) antigo(s) removido(s); backups protegidos e último íntegro preservados."), CancellationToken.None);
        }

        return removed.Count;
    }

    private static List<BackupFileEntry> FilterManifestFiles(BackupManifest manifest, RestoreOptions options)
    {
        return manifest.Files.Where(f =>
        {
            if (!options.SelectedComponents.HasFlag(f.Component))
                return false;

            if (!string.IsNullOrWhiteSpace(options.SingleInstanceId))
            {
                string target = options.SingleInstanceId.Trim();
                if (f.ArchivePath.StartsWith("files/install/instances/", StringComparison.OrdinalIgnoreCase))
                {
                    string sub = f.ArchivePath["files/install/instances/".Length..];
                    string id = sub.Split('/')[0];
                    return string.Equals(id, target, StringComparison.OrdinalIgnoreCase);
                }
                if (f.Component == BackupComponents.ServerCfgs)
                {
                    string file = Path.GetFileName(f.ArchivePath);
                    var m = ServerMasterCfgRegex().Match(file);
                    if (m.Success)
                        return string.Equals(m.Groups[1].Value, target, StringComparison.OrdinalIgnoreCase);
                }
            }
            return true;
        }).ToList();
    }

    private static IReadOnlyList<string> ResolveAffectedInstanceIds(
        BackupManifest manifest,
        IReadOnlyList<BackupFileEntry> selected,
        RestoreOptions options)
    {
        if (options.ImportAsNewInstance && !string.IsNullOrWhiteSpace(options.NewInstanceId))
            return [options.NewInstanceId.Trim()];

        if (!string.IsNullOrWhiteSpace(options.SingleInstanceId))
            return [options.SingleInstanceId.Trim()];

        if (selected.Any(f => f.Component == BackupComponents.Instances))
            return manifest.InstanceIds;

        return [];
    }

    private async Task<JsonObject?> TryLoadCurrentInstancesAsync(CancellationToken token)
    {
        string path = Path.Combine(profileDirectory, "instances.json");
        if (!File.Exists(path)) return null;
        try
        {
            byte[] raw = await File.ReadAllBytesAsync(path, token);
            return JsonNode.Parse(ProfileProtection.Decode(raw)) as JsonObject;
        }
        catch { return null; }
    }

    private static JsonObject BuildRestoredInstancesDocument(
        JsonObject? currentDoc,
        JsonObject importedDoc,
        BackupManifest manifest,
        RestoreOptions options,
        Dictionary<string, PortableCredentialEntry>? decryptedCreds,
        List<string> credAlerts)
    {
        var importedArr = importedDoc["instances"] as JsonArray ?? new JsonArray();

        if (options.ImportAsNewInstance)
        {
            if (string.IsNullOrWhiteSpace(options.NewInstanceId))
                throw new ArgumentException("Indique o novo identificador da instância a importar.");

            var source = !string.IsNullOrWhiteSpace(options.SingleInstanceId)
                ? importedArr.OfType<JsonObject>().FirstOrDefault(x => string.Equals(x["id"]?.GetValue<string>(), options.SingleInstanceId.Trim(), StringComparison.OrdinalIgnoreCase))
                : importedArr.OfType<JsonObject>().FirstOrDefault();

            if (source is null)
                throw new InvalidDataException("Nenhuma instância encontrada no backup para importar.");

            string srcId = source["id"]?.GetValue<string>() ?? "";
            var clone = (JsonObject)source.DeepClone();
            clone["id"] = options.NewInstanceId.Trim();
            if (clone["config"] is not JsonObject cfg)
            {
                cfg = new JsonObject();
                clone["config"] = cfg;
            }
            if (options.NewInstancePort is int port)
                cfg["port"] = port;

            if (decryptedCreds is not null && decryptedCreds.TryGetValue(srcId, out var cred) && !string.IsNullOrEmpty(cred.ServerPassword))
                cfg["password"] = cred.ServerPassword;

            var baseDoc = currentDoc is not null
                ? (JsonObject)currentDoc.DeepClone()
                : new JsonObject { ["schemaVersion"] = 1, ["instances"] = new JsonArray() };
            var targetArr = (JsonArray)baseDoc["instances"]!;
            targetArr.Add(ProfileStore.Normalize(clone, targetArr.Count));
            return baseDoc;
        }

        // Apply decrypted passwords onto matching imported entries
        if (decryptedCreds is not null)
        {
            foreach (var entry in importedArr.OfType<JsonObject>())
            {
                string id = entry["id"]?.GetValue<string>() ?? "";
                if (decryptedCreds.TryGetValue(id, out var cred) && !string.IsNullOrEmpty(cred.ServerPassword))
                {
                    if (entry["config"] is JsonObject cfg)
                        cfg["password"] = cred.ServerPassword;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(options.SingleInstanceId) && currentDoc is not null)
        {
            string targetId = options.SingleInstanceId.Trim();
            var match = importedArr.OfType<JsonObject>()
                .FirstOrDefault(x => string.Equals(x["id"]?.GetValue<string>(), targetId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"Instância '{targetId}' não encontrada no backup.");

            var baseDoc = (JsonObject)currentDoc.DeepClone();
            var targetArr = (JsonArray)baseDoc["instances"]!;
            int existingIdx = targetArr.ToList().FindIndex(x => string.Equals(x?["id"]?.GetValue<string>(), targetId, StringComparison.OrdinalIgnoreCase));
            var normalized = ProfileStore.Normalize((JsonObject)match.DeepClone(), existingIdx >= 0 ? existingIdx : targetArr.Count);
            if (existingIdx >= 0) targetArr[existingIdx] = normalized;
            else targetArr.Add(normalized);
            return baseDoc;
        }

        if (manifest.Portability == BackupPortabilityMode.PortableNoCredentials && credAlerts.Count == 0)
        {
            foreach (var id in manifest.InstanceIds)
                credAlerts.Add($"{id}: reconfigure password/RCON após importação portátil");
        }

        return importedDoc;
    }

    private static string? MapArchivePathToDestination(
        string archivePath,
        string profileDir,
        string? installRoot,
        RestoreOptions options)
    {
        if (archivePath.StartsWith("files/profile/", StringComparison.OrdinalIgnoreCase))
        {
            string rel = archivePath["files/profile/".Length..].Replace('/', Path.DirectorySeparatorChar);
            return Path.Combine(profileDir, rel);
        }

        if (archivePath.StartsWith("files/install/", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(installRoot))
        {
            string rel = archivePath["files/install/".Length..];
            if (options.ImportAsNewInstance && !string.IsNullOrWhiteSpace(options.NewInstanceId))
            {
                string newId = options.NewInstanceId.Trim();
                if (rel.StartsWith("cs2-base/game/csgo/cfg/servermaster-", StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(installRoot, "cs2-base", "game", "csgo", "cfg", ServerConfigGenerator.GetConfigFileName(newId));
                if (rel.StartsWith("instances/", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = rel.Split('/', 3);
                    if (parts.Length == 3)
                        rel = $"instances/{newId}/{parts[2]}";
                }
            }
            return Path.Combine(installRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        }

        return null;
    }

    private static async Task SnapshotForRollbackAsync(
        string destPath,
        string rollbackDir,
        List<(string DestPath, string? SavedBackupPath, bool Existed)> snapshots,
        CancellationToken token)
    {
        if (snapshots.Any(s => string.Equals(s.DestPath, destPath, StringComparison.OrdinalIgnoreCase)))
            return;

        if (File.Exists(destPath))
        {
            string saved = Path.Combine(rollbackDir, Guid.NewGuid().ToString("N"));
            await using var src = File.OpenRead(destPath);
            await using var dst = File.Create(saved);
            await src.CopyToAsync(dst, token);
            snapshots.Add((destPath, saved, true));
        }
        else
        {
            snapshots.Add((destPath, null, false));
        }
    }

    private static void RollbackFiles(List<(string DestPath, string? SavedBackupPath, bool Existed)> snapshots)
    {
        foreach (var (destPath, saved, existed) in snapshots)
        {
            try
            {
                if (existed && saved is not null && File.Exists(saved))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    File.Copy(saved, destPath, true);
                }
                else if (!existed && File.Exists(destPath))
                {
                    File.Delete(destPath);
                }
            }
            catch { }
        }
    }

    private static IEnumerable<string> EnumerateRealFilesSkippingReparseAndRuntime(string rootDir, string? skipTopLevelDirName)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);
        bool isRoot = true;
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            foreach (string file in Directory.EnumerateFiles(current))
            {
                if (DirectoryJunctionHelper.IsReparsePoint(file)) continue;
                yield return file;
            }
            foreach (string sub in Directory.EnumerateDirectories(current))
            {
                if (isRoot && !string.IsNullOrEmpty(skipTopLevelDirName) &&
                    string.Equals(Path.GetFileName(sub), skipTopLevelDirName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (DirectoryJunctionHelper.IsReparsePoint(sub)) continue;
                stack.Push(sub);
            }
            isRoot = false;
        }
    }

    private static void AddMemoryPayload(
        List<BackupPayloadSource> payload,
        string archivePath,
        BackupComponents component,
        byte[] bytes) =>
        payload.Add(new BackupPayloadSource(archivePath, component, null, bytes, bytes.Length));

    private static void AddFilePayload(
        List<BackupPayloadSource> payload,
        string archivePath,
        BackupComponents component,
        string sourcePath)
    {
        var info = new FileInfo(sourcePath);
        payload.Add(new BackupPayloadSource(archivePath, component, sourcePath, null, info.Length));
    }

    private static bool IsPortableSanitizableConfig(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ini", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".toml", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<BackupFileEntry> WritePayloadSourceAsync(
        ZipArchive zip,
        BackupPayloadSource item,
        CancellationToken token)
    {
        var ze = zip.CreateEntry(item.ArchivePath, CompressionLevel.Optimal);
        if (item.InMemoryBytes is byte[] bytes)
        {
            string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            await using var zs = ze.Open();
            await zs.WriteAsync(bytes, token).ConfigureAwait(false);
            return new BackupFileEntry(item.ArchivePath, item.Component, bytes.Length, hash);
        }

        // Stream file directly in chunks so large binaries never allocate complete buffers in RAM.
        await using var src = new FileStream(
            item.SourceFilePath!,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            81920,
            useAsync: true);
        await using var dest = ze.Open();
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        long actualBytes = 0;
        int read;
        while ((read = await src.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
            await dest.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            actualBytes += read;
        }
        return new BackupFileEntry(item.ArchivePath, item.Component, actualBytes, Convert.ToHexStringLower(hasher.GetHashAndReset()));
    }

    private static Task TryAddFileAsync(
        string sourcePath,
        string archivePath,
        BackupComponents component,
        List<BackupPayloadSource> payload,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(sourcePath)) return Task.CompletedTask;
        ArchiveSecurity.EnsureNoReparsePoints(sourcePath);
        AddFilePayload(payload, archivePath, component, sourcePath);
        return Task.CompletedTask;
    }

    private static async Task TryAddTextOrFileAsync(
        string sourcePath,
        string archivePath,
        BackupComponents component,
        List<BackupPayloadSource> payload,
        bool sanitizePortable,
        CancellationToken token)
    {
        if (!File.Exists(sourcePath)) return;
        ArchiveSecurity.EnsureNoReparsePoints(sourcePath);
        if (sanitizePortable)
        {
            string raw = await ReadTextSharedAsync(sourcePath, token).ConfigureAwait(false);
            AddMemoryPayload(payload, archivePath, component, Encoding.UTF8.GetBytes(BackupCrypto.SanitizeLogOrHistoryForPortableExport(raw)));
        }
        else
        {
            AddFilePayload(payload, archivePath, component, sourcePath);
        }
    }

    private static async Task AddDirectoryFilesAsync(
        string rootDir,
        string archivePrefix,
        BackupComponents component,
        List<BackupPayloadSource> payload,
        Func<string, bool> predicate,
        bool sanitizePortable,
        CancellationToken token)
    {
        ArchiveSecurity.EnsureNoReparsePoints(rootDir);
        string fullRoot = Path.GetFullPath(rootDir);
        foreach (string file in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            if (!predicate(file)) continue;
            var info = new FileInfo(file);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            string rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            string archivePath = $"{archivePrefix}/{rel}";
            if (sanitizePortable)
            {
                string raw = await ReadTextSharedAsync(file, token).ConfigureAwait(false);
                AddMemoryPayload(payload, archivePath, component, Encoding.UTF8.GetBytes(BackupCrypto.SanitizeLogOrHistoryForPortableExport(raw)));
            }
            else
            {
                AddFilePayload(payload, archivePath, component, file);
            }
        }
    }

    private static async Task<string> ReadTextSharedAsync(string path, CancellationToken token) =>
        Encoding.UTF8.GetString(await ReadFileBytesSharedAsync(path, token).ConfigureAwait(false));

    private static async Task<byte[]> ReadFileBytesSharedAsync(string path, CancellationToken token)
    {
        // Active cs2.exe/CounterStrikeSharp loggers hold write handles with FileShare.Read;
        // File.ReadAllBytesAsync defaults to FileShare.Read and fails with sharing violations on Windows.
        await using var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            81920,
            useAsync: true);
        using var ms = new MemoryStream(fs.CanSeek && fs.Length > 0 && fs.Length <= int.MaxValue ? (int)fs.Length : 4096);
        await fs.CopyToAsync(ms, token).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static byte[] TryDecodeProfileBytes(byte[] raw)
    {
        try { return ProfileProtection.Decode(raw); }
        catch (IOException) { return raw; }
    }

    private static byte[] TryDecodeProfileBytesStrict(byte[] raw, BackupPortabilityMode portability)
    {
        if (portability == BackupPortabilityMode.LocalProtected && ProfileProtection.IsProtected(raw))
            return ProfileProtection.Decode(raw);
        return TryDecodeProfileBytes(raw);
    }

    private static async Task<string?> TryReadProtectedRconSecretAsync(string installationRoot, string instanceId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return null;
        string path = ServerConfigGenerator.GetProtectedRconPath(installationRoot, instanceId);
        if (!File.Exists(path)) return null;
        try
        {
            byte[] stored = await File.ReadAllBytesAsync(path, token);
            return Encoding.UTF8.GetString(ProfileProtection.Decode(stored)).Trim();
        }
        catch { return null; }
    }

    private static string? TryDecodeStringSecret(byte[] raw)
    {
        try { return Encoding.UTF8.GetString(ProfileProtection.Decode(raw)).Trim(); }
        catch { return null; }
    }

    private static string ExtractInstanceIdFromRconPath(string archivePath)
    {
        const string prefix = "files/install/instances/";
        if (!archivePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return "";
        return archivePath[prefix.Length..].Split('/')[0];
    }

    public static void ValidateStorageDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Indique um diretório absoluto válido para os backups.");
        string full = Path.GetFullPath(path.Trim());
        if (full.StartsWith(@"C:\CS2Manager", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Não é permitido guardar backups da V2 dentro da instalação V1.");
        ArchiveSecurity.EnsureNoReparsePoints(full);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }
}
