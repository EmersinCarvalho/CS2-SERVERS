using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;

namespace CS2Servers.Core.Retake;

public sealed class PersistedRetakeInstanceState
{
    public string InstanceId { get; set; } = string.Empty;
    public int IntegrationId { get; set; }
    public bool IsPaused { get; set; }
    public AutomaticRetakeAutomationState State { get; set; } = AutomaticRetakeAutomationState.Disabled;
    public RetakeRuntimeProfileKind CurrentProfile { get; set; } = RetakeRuntimeProfileKind.Original;
    public RetakeRuntimeProfileKind DesiredProfile { get; set; } = RetakeRuntimeProfileKind.Original;
    public bool? BricsConfirmedLoaded { get; set; }
    public int? ActiveRoomId { get; set; }
    public int? LastHandledRoomId { get; set; }
    public int? PlayersInRoom { get; set; }
    public int? MaxRoomPlayers { get; set; }
    public int? CaptainsCount { get; set; }
    public bool? CaptainsSelected { get; set; }
    public string? RoomPhase { get; set; }
    public bool MatchActive { get; set; }
    public bool ServerReleased { get; set; }
    public int ConsecutiveReleaseConfirmations { get; set; }
    public DateTimeOffset? ReleaseFirstConfirmedAtUtc { get; set; }
    public DateTimeOffset? LastCheckedAtUtc { get; set; }
    public DateTimeOffset? NextCheckAtUtc { get; set; }
    public DateTimeOffset? LastApiConfirmationAtUtc { get; set; }
    public DateTimeOffset? LastTransitionAtUtc { get; set; }
    public double? LastRestartDurationSeconds { get; set; }
    public int RecoveryAttempts { get; set; }
    public DateTimeOffset? RecoveryWindowStartUtc { get; set; }
    public string? InterruptedTransition { get; set; }
    public int? InterruptedTransitionRoomId { get; set; }
    public string? LastError { get; set; }
    public bool ApiEndpointSupported { get; set; } = true;
}

public sealed class AutomaticRetakeStoreDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<AutomaticRetakeInstanceConfigDto> Configs { get; set; } = [];
    public List<PersistedRetakeInstanceState> States { get; set; } = [];
    public List<RetakeTransitionHistoryEntryDto> History { get; set; } = [];
}

/// <summary>
/// Atomic JSON persistence store for Automatic Retake configurations, runtime states, and transition history.
/// Never stores credentials, bearer tokens, or player personal data.
/// </summary>
public sealed class AutomaticRetakeStore
{
    public const string FileName = "automatic-retake.json";
    public const int MaxHistoryEntries = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string filePath;
    private readonly string backupPath;
    private readonly string lockPath;
    private readonly SemaphoreSlim gate = new(1, 1);

    public AutomaticRetakeStore(string profileDirectory)
    {
        string dir = Path.GetFullPath(profileDirectory);
        filePath = Path.Combine(dir, FileName);
        backupPath = filePath + ".bak";
        lockPath = filePath + ".lock";
    }

    public string FilePath => filePath;

    public async Task<AutomaticRetakeStoreDocument> LoadAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var fileLock = await AcquireFileLockAsync(token).ConfigureAwait(false);
            return await LoadUnlockedAsync(token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveAsync(AutomaticRetakeStoreDocument document, CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var fileLock = await AcquireFileLockAsync(token).ConfigureAwait(false);
            await SaveUnlockedAsync(document, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<FileStream?> AcquireFileLockAsync(CancellationToken token)
    {
        string? dir = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && Environment.TickCount64 < deadline)
            {
                await Task.Delay(25, token).ConfigureAwait(false);
            }
        }
    }

    private async Task<AutomaticRetakeStoreDocument> LoadUnlockedAsync(CancellationToken token)
    {
        var primary = await TryReadAsync(filePath, token).ConfigureAwait(false);
        if (primary is not null)
            return primary;

        var backup = await TryReadAsync(backupPath, token).ConfigureAwait(false);
        if (backup is not null)
        {
            try
            {
                byte[] backupBytes = await File.ReadAllBytesAsync(backupPath, token).ConfigureAwait(false);
                await WriteAtomicallyAsync(filePath, backupBytes, null, token).ConfigureAwait(false);
            }
            catch (IOException) { }
            return backup;
        }

        return new AutomaticRetakeStoreDocument();
    }

    private static async Task<AutomaticRetakeStoreDocument?> TryReadAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            string raw = await File.ReadAllTextAsync(path, Encoding.UTF8, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            return JsonSerializer.Deserialize<AutomaticRetakeStoreDocument>(raw, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task SaveUnlockedAsync(AutomaticRetakeStoreDocument doc, CancellationToken token)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (doc.History.Count > MaxHistoryEntries)
            doc.History = doc.History.OrderByDescending(h => h.TimestampUtc).Take(MaxHistoryEntries).ToList();

        // Sanitize password out of plaintext config if ever supplied (only allow blank/ephemeral in automatic-retake.json).
        for (int i = 0; i < doc.Configs.Count; i++)
        {
            if (!string.IsNullOrEmpty(doc.Configs[i].RetakePassword))
                doc.Configs[i] = doc.Configs[i] with { RetakePassword = string.Empty };
        }

        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(doc, JsonOptions));
        await WriteAtomicallyAsync(filePath, bytes, backupPath, token).ConfigureAwait(false);
    }

    private static async Task WriteAtomicallyAsync(string destinationPath, byte[] bytes, string? bakPath, CancellationToken token)
    {
        string tempPath = $"{destinationPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await fs.WriteAsync(bytes, token).ConfigureAwait(false);
                await fs.FlushAsync(token).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(destinationPath))
            {
                if (!string.IsNullOrEmpty(bakPath))
                    File.Replace(tempPath, destinationPath, bakPath, ignoreMetadataErrors: true);
                else
                    File.Move(tempPath, destinationPath, overwrite: true);
            }
            else
            {
                File.Move(tempPath, destinationPath, overwrite: true);
                if (!string.IsNullOrEmpty(bakPath))
                {
                    try { File.Copy(destinationPath, bakPath, overwrite: true); } catch (IOException) { }
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException) { }
        }
    }
}
