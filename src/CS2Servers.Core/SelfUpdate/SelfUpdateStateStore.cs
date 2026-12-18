using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.Backups;

namespace CS2Servers.Core.SelfUpdate;

public sealed record SelfUpdateStateRecord(
    string ActiveRunId,
    SelfUpdateOperationState State,
    string PreviousVersion,
    string? TargetVersion,
    string InstallDirectory,
    string? StagingDirectory,
    string? ExtractedPackageDirectory,
    string? InstallBackupDirectory,
    string? DataBackupId,
    string? WatchdogLeaseId,
    bool RequiresServerStop,
    bool DataMigrated,
    SignatureStatus SignatureStatus,
    string PhaseMessage,
    string? LastError,
    SelfUpdateManifest? Manifest,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset UpdatedAtUtc)
{
    public static SelfUpdateStateRecord CreateIdle(string installedVersion, string installDir, DateTimeOffset now) => new(
        "",
        SelfUpdateOperationState.Idle,
        installedVersion,
        null,
        installDir,
        null,
        null,
        null,
        null,
        null,
        false,
        false,
        SignatureStatus.NotVerified,
        "Sem operação ativa.",
        null,
        null,
        now,
        now);
}

public sealed record CurrentInstallVersionRecord(
    string Version,
    string? PreviousVersion,
    string? BackupDirectory,
    DateTimeOffset InstalledAtUtc);

public sealed class SelfUpdateStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string profileDirectory;
    private readonly SemaphoreSlim ioGate = new(1, 1);

    public SelfUpdateStateStore(string profileDirectory)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
    }

    public string StatePath => Path.Combine(profileDirectory, "self-update-state.json");
    public string LogPath => Path.Combine(profileDirectory, "logs", "updater.log");

    public async Task<SelfUpdateStateRecord> LoadAsync(string fallbackInstalledVersion, string fallbackInstallDir, CancellationToken token = default)
    {
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (string path in new[] { StatePath, StatePath + ".bak" })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var doc = JsonSerializer.Deserialize<SelfUpdateStateRecord>(
                        await File.ReadAllTextAsync(path, token).ConfigureAwait(false),
                        JsonOptions);
                    if (doc is not null)
                        return doc;
                }
                catch { }
            }
            return SelfUpdateStateRecord.CreateIdle(fallbackInstalledVersion, fallbackInstallDir, DateTimeOffset.UtcNow);
        }
        finally
        {
            ioGate.Release();
        }
    }

    public async Task SaveAsync(SelfUpdateStateRecord state, CancellationToken token = default)
    {
        var updated = state with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(profileDirectory);
            string tmp = StatePath + ".tmp";
            string bak = StatePath + ".bak";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(updated, JsonOptions), new UTF8Encoding(false), token).ConfigureAwait(false);
            if (File.Exists(StatePath))
                File.Copy(StatePath, bak, overwrite: true);
            File.Move(tmp, StatePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(StatePath + ".tmp")) File.Delete(StatePath + ".tmp"); } catch { }
            ioGate.Release();
        }
    }

    public static string GetCurrentVersionMarkerPath(string installDirectory) =>
        Path.Combine(Path.GetFullPath(installDirectory), "current-version.json");

    public static CurrentInstallVersionRecord? TryReadInstallVersion(string installDirectory)
    {
        string path = GetCurrentVersionMarkerPath(installDirectory);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<CurrentInstallVersionRecord>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static async Task WriteInstallVersionAsync(string installDirectory, CurrentInstallVersionRecord record, CancellationToken token = default)
    {
        string full = Path.GetFullPath(installDirectory);
        Directory.CreateDirectory(full);
        string path = GetCurrentVersionMarkerPath(full);
        string tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(record, JsonOptions), new UTF8Encoding(false), token).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }

    public void Log(string level, string component, string message)
    {
        string safe = BackupCrypto.SanitizeLogOrHistoryForPortableExport(message ?? "")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level.ToUpperInvariant()}] [{component}] {safe}{Environment.NewLine}";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length >= 2L * 1024 * 1024)
                File.Move(LogPath, LogPath + ".bak", overwrite: true);
            File.AppendAllText(LogPath, line, new UTF8Encoding(false));
        }
        catch { }
    }
}
