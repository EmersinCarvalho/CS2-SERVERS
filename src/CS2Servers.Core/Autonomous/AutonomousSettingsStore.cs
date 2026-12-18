using System.Text;
using System.Text.Json;
using CS2Servers.Contracts;

namespace CS2Servers.Core.Autonomous;

public sealed record WorkerRecoveryRecord(
    int ConsecutiveFailures,
    IReadOnlyList<DateTimeOffset> FailureTimestampsUtc,
    bool IsCircuitBroken,
    string? LastCrashSummary,
    DateTimeOffset? CircuitBrokenAtUtc);

public sealed class AutonomousSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string profileDirectory;
    private readonly SemaphoreSlim ioGate = new(1, 1);

    public AutonomousSettingsStore(string profileDirectory)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
    }

    public string SettingsPath => Path.Combine(profileDirectory, "worker-settings.json");
    public string RecoveryPath => Path.Combine(profileDirectory, "worker-recovery.json");

    public static AutonomousSettingsDto CreateDefaults() => new(
        StartWithWindows: false,
        ContinueAfterUiClose: true,
        RecoverWorkerAfterFailure: true,
        RestorePreviouslyActiveServers: true,
        AutoReconnectUi: true,
        MaxWorkerRestartAttempts: 5,
        WorkerFailureWindowMinutes: 30,
        UpdatedAtUtc: DateTimeOffset.UtcNow);

    public async Task<AutonomousSettingsDto> LoadAsync(CancellationToken token = default)
    {
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (string path in new[] { SettingsPath, SettingsPath + ".bak" })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var loaded = JsonSerializer.Deserialize<AutonomousSettingsDto>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false), JsonOptions);
                    if (loaded is not null)
                        return Normalize(loaded);
                }
                catch { }
            }
            return CreateDefaults();
        }
        finally
        {
            ioGate.Release();
        }
    }

    public async Task<AutonomousSettingsDto> SaveAsync(AutonomousSettingsDto settings, CancellationToken token = default)
    {
        var normalized = Normalize(settings) with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(profileDirectory);
            string tmp = SettingsPath + ".tmp";
            string bak = SettingsPath + ".bak";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(normalized, JsonOptions), new UTF8Encoding(false), token).ConfigureAwait(false);
            if (File.Exists(SettingsPath))
                File.Copy(SettingsPath, bak, overwrite: true);
            File.Move(tmp, SettingsPath, overwrite: true);
            return normalized;
        }
        finally
        {
            try { if (File.Exists(SettingsPath + ".tmp")) File.Delete(SettingsPath + ".tmp"); } catch { }
            ioGate.Release();
        }
    }

    public async Task<WorkerRecoveryRecord> LoadRecoveryAsync(CancellationToken token = default)
    {
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (string path in new[] { RecoveryPath, RecoveryPath + ".bak" })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var rec = JsonSerializer.Deserialize<WorkerRecoveryRecord>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false), JsonOptions);
                    if (rec is not null) return rec;
                }
                catch { }
            }
            return new WorkerRecoveryRecord(0, [], false, null, null);
        }
        finally
        {
            ioGate.Release();
        }
    }

    public async Task SaveRecoveryAsync(WorkerRecoveryRecord record, CancellationToken token = default)
    {
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(profileDirectory);
            string tmp = RecoveryPath + ".tmp";
            string bak = RecoveryPath + ".bak";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(record, JsonOptions), new UTF8Encoding(false), token).ConfigureAwait(false);
            if (File.Exists(RecoveryPath))
                File.Copy(RecoveryPath, bak, overwrite: true);
            File.Move(tmp, RecoveryPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(RecoveryPath + ".tmp")) File.Delete(RecoveryPath + ".tmp"); } catch { }
            ioGate.Release();
        }
    }

    private static AutonomousSettingsDto Normalize(AutonomousSettingsDto s) => s with
    {
        MaxWorkerRestartAttempts = Math.Clamp(s.MaxWorkerRestartAttempts, 1, 20),
        WorkerFailureWindowMinutes = Math.Clamp(s.WorkerFailureWindowMinutes, 1, 1440)
    };
}
