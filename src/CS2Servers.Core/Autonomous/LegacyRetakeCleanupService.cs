using System.Text;
using System.Text.Json;
using CS2Servers.Contracts;
using CS2Servers.Core.Notifications;

namespace CS2Servers.Core.Autonomous;

public sealed record LegacyRetakeCleanupResult(
    bool Migrated,
    string? BackupDirectory,
    IReadOnlyList<string> InstancesPendingRestoreOnNextRestart,
    string Summary);

/// <summary>
/// One-shot idempotent cleanup/migration for installations upgrading from v2.2.15 (which had Automatic Retake)
/// to v2.2.16 (where Automatic Retake was removed from the manager in favor of a future BricsPlugin module).
/// Never stops running CS2 processes, never modifies instances.json, DPAPI credentials, or shared plugins.
/// </summary>
public static class LegacyRetakeCleanupService
{
    public const string LegacyFileName = "automatic-retake.json";
    public const string MarkerFileName = "legacy-retake-cleanup-v2.2.16.json";
    public const string NotificationKeyPrefix = "legacy-retake-restore:";

    private sealed record MarkerDocument(
        int SchemaVersion,
        DateTimeOffset CompletedAtUtc,
        bool FoundLegacyConfig,
        string? BackupDirectory,
        IReadOnlyList<string> PendingRestoreInstances);

    public static async Task<LegacyRetakeCleanupResult> RunIfNeededAsync(
        string profileDirectory,
        IReadOnlySet<string>? currentlyRunningInstanceIds = null,
        NotificationCenterService? notifications = null,
        TimeProvider? timeProvider = null,
        CancellationToken token = default)
    {
        string dir = Path.GetFullPath(profileDirectory);
        string markerPath = Path.Combine(dir, MarkerFileName);
        if (File.Exists(markerPath))
            return new LegacyRetakeCleanupResult(false, null, [], "Migração legada v2.2.15 já concluída.");

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        string legacyPath = Path.Combine(dir, LegacyFileName);
        string legacyBakPath = legacyPath + ".bak";
        string legacyLockPath = legacyPath + ".lock";
        bool hasLegacy = File.Exists(legacyPath) || File.Exists(legacyBakPath);

        if (!hasLegacy)
        {
            await WriteMarkerAsync(markerPath, new MarkerDocument(1, now, false, null, []), token).ConfigureAwait(false);
            return new LegacyRetakeCleanupResult(false, null, [], "Nenhuma configuração legada de Retake automático encontrada.");
        }

        // 1. Create a full safety backup BEFORE touching any file.
        string backupDir = Path.Combine(dir, "migrations", $"backup-v2.2.15-{now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(backupDir);
        foreach (string fileName in new[]
        {
            LegacyFileName,
            LegacyFileName + ".bak",
            "site-integrations.json",
            "site-integrations.json.bak",
            "instances.json",
            "notifications.json"
        })
        {
            string src = Path.Combine(dir, fileName);
            if (File.Exists(src))
            {
                try { File.Copy(src, Path.Combine(backupDir, fileName), overwrite: true); }
                catch { }
            }
        }

        // 2. Inspect legacy file read-only to identify instances left in temporary Retake profile.
        var pendingRestore = new List<string>();
        try
        {
            string readCandidate = File.Exists(legacyPath) ? legacyPath : legacyBakPath;
            string json = await File.ReadAllTextAsync(readCandidate, token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("States", out var statesEl) && statesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var st in statesEl.EnumerateArray())
                {
                    if (st.ValueKind != JsonValueKind.Object) continue;
                    string? instId = st.TryGetProperty("InstanceId", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(instId)) continue;

                    string? curProfile = st.TryGetProperty("CurrentProfile", out var cpEl)
                        ? (cpEl.ValueKind == JsonValueKind.String ? cpEl.GetString() : cpEl.ToString())
                        : null;
                    string? interrupted = st.TryGetProperty("InterruptedTransition", out var itEl) && itEl.ValueKind == JsonValueKind.String
                        ? itEl.GetString()
                        : null;

                    bool wasRetake = string.Equals(curProfile, "Retake", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(curProfile, "1", StringComparison.Ordinal)
                        || !string.IsNullOrWhiteSpace(interrupted);

                    if (wasRetake && !pendingRestore.Contains(instId, StringComparer.OrdinalIgnoreCase))
                        pendingRestore.Add(instId);
                }
            }
        }
        catch { /* Backup already saved; continue cleanup safely. */ }

        // 3. Remove active obsolete Retake files (backup copy remains safe in migrations\).
        foreach (string obsolete in new[] { legacyPath, legacyBakPath, legacyLockPath })
        {
            try
            {
                if (File.Exists(obsolete))
                    File.Delete(obsolete);
            }
            catch { }
        }

        // 4. Never stop running processes: notify user that original configuration returns on next safe restart.
        var activePending = new List<string>();
        foreach (string instId in pendingRestore)
        {
            bool isRunning = currentlyRunningInstanceIds is null || currentlyRunningInstanceIds.Contains(instId);
            if (!isRunning) continue;
            activePending.Add(instId);

            if (notifications is not null)
            {
                await notifications.RecordOrUpdateAsync(
                    "Configuração original será restaurada no próximo arranque seguro",
                    $"A instância '{instId}' ainda estava associada ao antigo perfil temporário de Retake automático da v2.2.15. O servidor não foi interrompido; ao reiniciar manualmente, a configuração original definida pelo utilizador será restaurada.",
                    NotificationSource.Worker,
                    NotificationCategory.Info,
                    NotificationKeyPrefix + instId,
                    isResolvableAlert: true,
                    instanceOrComponentId: instId,
                    targetModule: "Servers",
                    errorCode: "LEGACY_RETAKE_PENDING_RESTORE",
                    displaySourceName: instId,
                    token: token).ConfigureAwait(false);
            }
        }

        await WriteMarkerAsync(markerPath, new MarkerDocument(1, now, true, backupDir, activePending), token).ConfigureAwait(false);
        return new LegacyRetakeCleanupResult(
            true,
            backupDir,
            activePending,
            activePending.Count > 0
                ? $"Configuração legada de Retake removida com backup. {activePending.Count} instância(s) restaurarão o perfil original no próximo arranque seguro."
                : "Configuração legada de Retake removida com backup; perfis originais preservados.");
    }

    private static async Task WriteMarkerAsync(string path, MarkerDocument marker, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        string json = JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), token).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }
}
