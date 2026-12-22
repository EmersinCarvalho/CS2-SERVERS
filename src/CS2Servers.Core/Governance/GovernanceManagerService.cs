using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.SelfUpdate;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Governance;

public sealed record GovernanceMetaDocument(
    int SchemaVersion,
    AutonomousOperationProfile SelectedProfile,
    ExternalAlertSettingsDto ExternalAlerts,
    IReadOnlyList<InstanceOperationPolicyDto>? InstancePolicies = null,
    bool IsAutomationPaused = false,
    DateTimeOffset? AutomationPausedAtUtc = null,
    string? AutomationPauseReason = null,
    bool HasExplicitProfileChoice = false);

public sealed class GovernanceManagerService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public const int CurrentSchemaVersion = 2;

    private readonly string profileDirectory;
    private readonly string metaPath;
    private readonly string metaBackupPath;
    private readonly AutonomousSettingsStore autonomousStore;
    private readonly MaintenanceOrchestratorService maintenanceOrchestrator;
    private readonly CentralUpdateCoordinatorService updateCoordinator;
    private readonly SelfUpdateCoordinatorService selfUpdateCoordinator;
    private readonly BackupMetadataStore backupStore;
    private readonly NotificationCenterService notificationCenter;
    private readonly Func<string?> resolveInstallRoot;
    private readonly OperationDecisionStore? decisionStore;
    private readonly Func<IReadOnlyList<CS2Servers.Core.Automation.AutomationTaskDefinition>>? getAutomationTasks;
    private readonly Func<bool, CancellationToken, Task>? onApplyWindowsAutostart;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim gate = new(1, 1);

    private GovernanceMetaDocument metaDoc = new(
        CurrentSchemaVersion,
        AutonomousOperationProfile.Manual,
        new ExternalAlertSettingsDto(),
        [],
        false,
        null,
        null,
        false);

    public event Action? Changed;

    public GovernanceManagerService(
        string profileDirectory,
        AutonomousSettingsStore autonomousStore,
        MaintenanceOrchestratorService maintenanceOrchestrator,
        CentralUpdateCoordinatorService updateCoordinator,
        SelfUpdateCoordinatorService selfUpdateCoordinator,
        BackupMetadataStore backupStore,
        NotificationCenterService notificationCenter,
        Func<string?> resolveInstallRoot,
        OperationDecisionStore? decisionStore = null,
        Func<IReadOnlyList<CS2Servers.Core.Automation.AutomationTaskDefinition>>? getAutomationTasks = null,
        TimeProvider? timeProvider = null,
        Func<bool, CancellationToken, Task>? onApplyWindowsAutostart = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        metaPath = Path.Combine(this.profileDirectory, "governance-settings.json");
        metaBackupPath = metaPath + ".bak";
        this.autonomousStore = autonomousStore;
        this.maintenanceOrchestrator = maintenanceOrchestrator;
        this.updateCoordinator = updateCoordinator;
        this.selfUpdateCoordinator = selfUpdateCoordinator;
        this.backupStore = backupStore;
        this.notificationCenter = notificationCenter;
        this.resolveInstallRoot = resolveInstallRoot;
        this.decisionStore = decisionStore;
        this.getAutomationTasks = getAutomationTasks;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.onApplyWindowsAutostart = onApplyWindowsAutostart;
    }

    public async Task InitializeAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            metaDoc = await ReadMetaInternalAsync(token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public GovernanceSettingsDto GetCurrentSettings()
    {
        var maint = maintenanceOrchestrator.GetSnapshot().Policy;
        var notifRet = notificationCenter.GetRetentionSettings();
        GovernanceMetaDocument metaSnapshot;
        gate.Wait();
        try { metaSnapshot = metaDoc; }
        finally { gate.Release(); }

        var maskedAlerts = metaSnapshot.ExternalAlerts with
        {
            // Never expose raw or DPAPI-encrypted webhook blob across UI DTOs; show masked summary only
            ProtectedWebhookUrl = null
        };

        return new GovernanceSettingsDto(
            metaSnapshot.SelectedProfile,
            ToDto(maint),
            notifRet,
            maskedAlerts,
            $"logs/: rotação automática; notificações <= {notifRet.MaxRetainedNotifications} ({notifRet.RetentionDays} dias)",
            metaSnapshot.InstancePolicies ?? [],
            metaSnapshot.IsAutomationPaused,
            metaSnapshot.AutomationPausedAtUtc,
            metaSnapshot.AutomationPauseReason,
            metaSnapshot.HasExplicitProfileChoice,
            BuildScheduleStatus(timeProvider.GetUtcNow(), metaSnapshot));
    }

    public AutonomousOperationProfile GetActiveProfile()
    {
        gate.Wait();
        try { return metaDoc.SelectedProfile; }
        finally { gate.Release(); }
    }

    public bool IsAutomationPaused()
    {
        gate.Wait();
        try { return metaDoc.IsAutomationPaused; }
        finally { gate.Release(); }
    }

    public InstanceOperationPolicyDto GetInstancePolicy(string instanceId)
    {
        gate.Wait();
        try
        {
            var match = metaDoc.InstancePolicies?.FirstOrDefault(p => string.Equals(p.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase));
            return match ?? new InstanceOperationPolicyDto(instanceId);
        }
        finally { gate.Release(); }
    }

    public async Task<GovernanceSettingsDto> SetAutomationPauseAsync(bool paused, string? reason = null, CancellationToken token = default)
    {
        var now = timeProvider.GetUtcNow();
        string? normalizedReason = paused
            ? (string.IsNullOrWhiteSpace(reason) ? "Pausado pelo utilizador" : reason.Trim())
            : null;

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            metaDoc = metaDoc with
            {
                SchemaVersion = CurrentSchemaVersion,
                IsAutomationPaused = paused,
                AutomationPausedAtUtc = paused ? now : null,
                AutomationPauseReason = normalizedReason
            };
            await WriteMetaInternalAsync(metaDoc, token).ConfigureAwait(false);
        }
        finally { gate.Release(); }

        if (decisionStore is not null)
        {
            await decisionStore.RecordAsync(new OperationDecisionRecord(
                Guid.NewGuid().ToString("N")[..12],
                paused ? "Pausar automações" : "Retomar automações",
                null,
                normalizedReason ?? "Automações retomadas pelo utilizador",
                now,
                now,
                true,
                paused ? "Pausado" : "Retomado",
                "Manual"), token).ConfigureAwait(false);
        }

        Changed?.Invoke();
        return GetCurrentSettings();
    }

    public OperationScheduleStatusDto BuildScheduleStatus(DateTimeOffset nowUtc, GovernanceMetaDocument? snapshotOverride = null)
    {
        GovernanceMetaDocument meta;
        if (snapshotOverride is not null)
        {
            meta = snapshotOverride;
        }
        else
        {
            gate.Wait();
            try { meta = metaDoc; }
            finally { gate.Release(); }
        }

        var (maintNext, maintDeferral, waitCount, waitSummary) = maintenanceOrchestrator.GetEffectiveScheduleSummary(nowUtc);

        DateTimeOffset? nextTaskUtc = null;
        string? nextTaskName = null;
        if (getAutomationTasks is not null && !meta.IsAutomationPaused && meta.SelectedProfile != AutonomousOperationProfile.Manual)
        {
            var due = getAutomationTasks()
                .Where(t => t.IsEnabled && t.NextRunUtc.HasValue)
                .OrderBy(t => t.NextRunUtc!.Value)
                .FirstOrDefault();
            if (due is not null)
            {
                nextTaskUtc = due.NextRunUtc;
                nextTaskName = due.Name;
            }
        }

        DateTimeOffset? nextUtc = null;
        string nextLabel;
        if (meta.IsAutomationPaused)
        {
            nextLabel = "Automações pausadas temporariamente";
        }
        else if (meta.SelectedProfile == AutonomousOperationProfile.Manual)
        {
            nextLabel = "Sem agendamento automático (modo Manual)";
        }
        else if (nextTaskUtc.HasValue && (!maintNext.HasValue || nextTaskUtc.Value <= maintNext.Value))
        {
            nextUtc = nextTaskUtc;
            nextLabel = $"{nextTaskName} ({nextTaskUtc.Value.ToLocalTime():dd/MM HH:mm})";
        }
        else if (maintNext.HasValue)
        {
            nextUtc = maintNext;
            nextLabel = $"Próxima janela de manutenção ({maintNext.Value.ToLocalTime():dd/MM HH:mm})";
        }
        else
        {
            nextLabel = "Sem janela ou tarefa agendada";
        }

        string? deferral = meta.IsAutomationPaused ? meta.AutomationPauseReason : maintDeferral;
        return new OperationScheduleStatusDto(
            meta.SelectedProfile,
            meta.IsAutomationPaused,
            meta.AutomationPauseReason,
            nextUtc,
            nextLabel,
            deferral,
            waitCount,
            waitSummary);
    }

    public string? TryUnprotectWebhookUrl()
    {
        string? blob;
        gate.Wait();
        try { blob = metaDoc.ExternalAlerts.ProtectedWebhookUrl; }
        finally { gate.Release(); }

        if (string.IsNullOrWhiteSpace(blob))
            return null;

        try
        {
            return Encoding.UTF8.GetString(ProfileProtection.Decode(Convert.FromBase64String(blob)));
        }
        catch
        {
            return null;
        }
    }

    public async Task<GovernanceSettingsDto> SaveSettingsAsync(
        GovernanceSettingsDto updated,
        string? newPlaintextWebhookUrl = null,
        CancellationToken token = default)
    {
        var maintPolicy = FromDto(updated.MaintenancePolicy);
        await maintenanceOrchestrator.UpdatePolicyAsync(maintPolicy, token).ConfigureAwait(false);
        await notificationCenter.SaveRetentionSettingsAsync(updated.NotificationRetention, token).ConfigureAwait(false);

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string? protectedBlob = metaDoc.ExternalAlerts.ProtectedWebhookUrl;
            string? maskedDisplay = metaDoc.ExternalAlerts.MaskedWebhookDisplay;

            if (newPlaintextWebhookUrl is not null)
            {
                if (string.IsNullOrWhiteSpace(newPlaintextWebhookUrl))
                {
                    protectedBlob = null;
                    maskedDisplay = null;
                }
                else
                {
                    ValidateWebhookDestination(newPlaintextWebhookUrl);
                    byte[] encoded = ProfileProtection.Encode(Encoding.UTF8.GetBytes(newPlaintextWebhookUrl.Trim()));
                    protectedBlob = Convert.ToBase64String(encoded);
                    maskedDisplay = SensitiveDataSanitizer.MaskWebhookUrl(newPlaintextWebhookUrl.Trim());
                }
            }

            var ext = updated.ExternalAlerts with
            {
                ProtectedWebhookUrl = protectedBlob,
                MaskedWebhookDisplay = maskedDisplay,
                MinIntervalSeconds = Math.Clamp(updated.ExternalAlerts.MinIntervalSeconds, 5, 3600)
            };

            var policies = updated.InstancePolicies ?? metaDoc.InstancePolicies ?? [];
            metaDoc = metaDoc with
            {
                SchemaVersion = CurrentSchemaVersion,
                SelectedProfile = updated.SelectedProfile,
                ExternalAlerts = ext,
                InstancePolicies = policies,
                IsAutomationPaused = updated.IsAutomationPaused,
                AutomationPausedAtUtc = updated.IsAutomationPaused ? (updated.AutomationPausedAtUtc ?? metaDoc.AutomationPausedAtUtc ?? timeProvider.GetUtcNow()) : null,
                AutomationPauseReason = updated.IsAutomationPaused ? updated.AutomationPauseReason : null,
                HasExplicitProfileChoice = updated.HasExplicitProfileChoice || metaDoc.HasExplicitProfileChoice
            };
            await WriteMetaInternalAsync(metaDoc, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        Changed?.Invoke();
        return GetCurrentSettings();
    }

    public Task<AutonomousProfilePreviewDto> PreviewProfileAsync(AutonomousOperationProfile targetProfile, CancellationToken token = default) =>
        AutonomousProfileService.PreviewAsync(
            targetProfile,
            autonomousStore,
            maintenanceOrchestrator,
            updateCoordinator,
            selfUpdateCoordinator,
            backupStore,
            token);

    public async Task<AutonomousProfilePreviewDto> ApplyProfileAsync(
        ApplyAutonomousProfileRequest request,
        CancellationToken token = default)
    {
        var preview = await AutonomousProfileService.ApplyAsync(
            request,
            resolveInstallRoot(),
            autonomousStore,
            maintenanceOrchestrator,
            updateCoordinator,
            selfUpdateCoordinator,
            backupStore,
            token).ConfigureAwait(false);

        if (request.ApplyWindowsAutostart.HasValue && onApplyWindowsAutostart is not null)
        {
            await onApplyWindowsAutostart(request.ApplyWindowsAutostart.Value, token).ConfigureAwait(false);
        }

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            metaDoc = metaDoc with
            {
                SchemaVersion = CurrentSchemaVersion,
                SelectedProfile = request.TargetProfile,
                InstancePolicies = request.InstancePolicies ?? metaDoc.InstancePolicies ?? [],
                HasExplicitProfileChoice = true
            };
            await WriteMetaInternalAsync(metaDoc, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        if (decisionStore is not null)
        {
            var now = timeProvider.GetUtcNow();
            await decisionStore.RecordAsync(new OperationDecisionRecord(
                Guid.NewGuid().ToString("N")[..12],
                $"Aplicar perfil {request.TargetProfile}",
                null,
                request.Reason ?? preview.Summary,
                now,
                now,
                true,
                "Aplicado",
                "Manual"), token).ConfigureAwait(false);
        }

        Changed?.Invoke();
        return preview;
    }

    public static void ValidateWebhookDestination(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("O destino do alerta externo tem de utilizar HTTPS válido.");
        }

        bool allowedDiscordHost = uri.Host.Equals("discord.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("discordapp.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("canary.discord.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("ptb.discord.com", StringComparison.OrdinalIgnoreCase);

        if (!allowedDiscordHost || !uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Apenas Webhooks oficiais Discord HTTPS (/api/webhooks/...) são permitidos neste canal.");
    }

    public static MaintenancePolicyConfigDto ToDto(MaintenancePolicy p) => new(
        p.OnlyWhenNoHumanPlayers,
        p.NeverAssumeUnknownPlayersZero,
        p.RequireExplicitAuthorizationForDestructive,
        p.AllowedDaysOfWeek ?? [],
        p.WindowStartLocal?.ToString("HH:mm", CultureInfo.InvariantCulture),
        p.WindowEndLocal?.ToString("HH:mm", CultureInfo.InvariantCulture),
        p.TimeZoneId,
        p.MaxDeferMinutes,
        p.ConnectedPlayersPolicy,
        p.AllowUrgentSecurityBypass,
        p.MaxAttempts,
        p.BaseBackoffMinutes,
        p.MaxBackoffMinutes,
        p.WarningScheduleSeconds ?? MaintenancePlayerWarningCoordinator.DefaultMilestonesSeconds,
        p.WarningMessageTemplate ?? MaintenancePlayerWarningCoordinator.DefaultTemplate);

    public static MaintenancePolicy FromDto(MaintenancePolicyConfigDto dto)
    {
        TimeOnly? start = TimeOnly.TryParseExact(dto.WindowStartLocal, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var s) ? s : null;
        TimeOnly? end = TimeOnly.TryParseExact(dto.WindowEndLocal, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) ? e : null;

        return new MaintenancePolicy(
            OnlyWhenNoHumanPlayers: dto.OnlyWhenNoHumanPlayers,
            NeverAssumeUnknownPlayersZero: dto.NeverAssumeUnknownPlayersZero,
            RequireExplicitAuthorizationForDestructive: dto.RequireExplicitAuthorizationForDestructive,
            AllowedDaysOfWeek: dto.AllowedDaysOfWeek?.Distinct().ToArray(),
            WindowStartLocal: start,
            WindowEndLocal: end,
            MaxAttempts: Math.Clamp(dto.MaxAttempts, 1, 20),
            BaseBackoffMinutes: Math.Clamp(dto.BaseBackoffMinutes, 1, 120),
            MaxBackoffMinutes: Math.Clamp(dto.MaxBackoffMinutes, 5, 1440),
            AntiStarvationAgeBoostMinutes: 30,
            NotifyBeforeStopSeconds: 0,
            TimeZoneId: string.IsNullOrWhiteSpace(dto.TimeZoneId) ? null : dto.TimeZoneId.Trim(),
            MaxDeferMinutes: Math.Clamp(dto.MaxDeferMinutes, 15, 10080),
            ConnectedPlayersPolicy: dto.ConnectedPlayersPolicy,
            AllowUrgentSecurityBypass: dto.AllowUrgentSecurityBypass,
            WarningScheduleSeconds: dto.WarningScheduleSeconds?.Where(x => x > 0 && x <= 3600).Distinct().OrderByDescending(x => x).ToArray()
                ?? MaintenancePlayerWarningCoordinator.DefaultMilestonesSeconds,
            WarningMessageTemplate: string.IsNullOrWhiteSpace(dto.WarningMessageTemplate)
                ? MaintenancePlayerWarningCoordinator.DefaultTemplate
                : dto.WarningMessageTemplate.Trim());
    }

    private async Task<GovernanceMetaDocument> ReadMetaInternalAsync(CancellationToken token)
    {
        foreach (string candidate in new[] { metaPath, metaBackupPath })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                string raw = await File.ReadAllTextAsync(candidate, token).ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize<GovernanceMetaDocument>(raw, JsonOptions);
                if (parsed is not null)
                {
                    // Safe migration rule: never infer automations on upgrade.
                    // Schema v1 records that defaulted to Custom without an explicit user choice migrate to Manual (preserving all other preferences).
                    bool hasExplicit = parsed.HasExplicitProfileChoice ||
                                       (parsed.SchemaVersion < CurrentSchemaVersion && parsed.SelectedProfile != AutonomousOperationProfile.Custom);
                    var resolvedProfile = (!hasExplicit && parsed.SelectedProfile == AutonomousOperationProfile.Custom)
                        ? AutonomousOperationProfile.Manual
                        : parsed.SelectedProfile;

                    return parsed with
                    {
                        SchemaVersion = CurrentSchemaVersion,
                        SelectedProfile = resolvedProfile,
                        ExternalAlerts = parsed.ExternalAlerts ?? new ExternalAlertSettingsDto(),
                        InstancePolicies = parsed.InstancePolicies ?? [],
                        HasExplicitProfileChoice = hasExplicit
                    };
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        }
        return new GovernanceMetaDocument(
            CurrentSchemaVersion,
            AutonomousOperationProfile.Manual,
            new ExternalAlertSettingsDto(),
            [],
            false,
            null,
            null,
            false);
    }

    private async Task WriteMetaInternalAsync(GovernanceMetaDocument document, CancellationToken token)
    {
        Directory.CreateDirectory(profileDirectory);
        string tmp = metaPath + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(document, JsonOptions), new UTF8Encoding(false), token).ConfigureAwait(false);
        if (File.Exists(metaPath))
            File.Copy(metaPath, metaBackupPath, overwrite: true);
        File.Move(tmp, metaPath, overwrite: true);
    }
}
