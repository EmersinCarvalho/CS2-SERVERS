using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CS2Servers.Core.SelfUpdate;

public sealed record WatchdogSuspensionLease(
    string LeaseId,
    int OwnerPid,
    string TargetVersion,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string Reason);

public sealed class WatchdogSuspensionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string profileDirectory;
    private readonly Func<int, bool> isProcessAlive;
    private readonly TimeProvider timeProvider;

    public WatchdogSuspensionStore(
        string profileDirectory,
        Func<int, bool>? isProcessAlive = null,
        TimeProvider? timeProvider = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.isProcessAlive = isProcessAlive ?? DefaultIsProcessAlive;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string LeasePath => Path.Combine(profileDirectory, "watchdog-suspend.json");

    public async Task<WatchdogSuspensionLease?> TryReadActiveAsync(CancellationToken token = default)
    {
        if (!File.Exists(LeasePath))
            return null;

        try
        {
            string raw = await File.ReadAllTextAsync(LeasePath, token).ConfigureAwait(false);
            var lease = JsonSerializer.Deserialize<WatchdogSuspensionLease>(raw, JsonOptions);
            if (lease is null) return null;

            if (timeProvider.GetUtcNow() >= lease.ExpiresAtUtc || !isProcessAlive(lease.OwnerPid))
                return null;

            return lease;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> IsSuspendedAsync(CancellationToken token = default) =>
        await TryReadActiveAsync(token).ConfigureAwait(false) is not null;

    public async Task<WatchdogSuspensionLease> AcquireAsync(
        int ownerPid,
        string targetVersion,
        TimeSpan duration,
        string reason,
        CancellationToken token = default)
    {
        var existing = await TryReadActiveAsync(token).ConfigureAwait(false);
        if (existing is not null && existing.OwnerPid != ownerPid)
            throw new IOException($"Watchdog já se encontra suspenso pelo atualizador PID {existing.OwnerPid} (versão {existing.TargetVersion}).");

        DateTimeOffset now = timeProvider.GetUtcNow();
        var lease = new WatchdogSuspensionLease(
            Guid.NewGuid().ToString("N")[..12],
            ownerPid,
            targetVersion,
            now,
            now.Add(duration <= TimeSpan.Zero ? TimeSpan.FromMinutes(10) : duration),
            reason);

        Directory.CreateDirectory(profileDirectory);
        string tmp = LeasePath + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(lease, JsonOptions), new UTF8Encoding(false), token).ConfigureAwait(false);
        File.Move(tmp, LeasePath, overwrite: true);
        return lease;
    }

    public Task ReleaseAsync(string leaseId, int ownerPid, CancellationToken token = default)
    {
        if (!File.Exists(LeasePath))
            return Task.CompletedTask;

        try
        {
            var cur = JsonSerializer.Deserialize<WatchdogSuspensionLease>(File.ReadAllText(LeasePath), JsonOptions);
            if (cur is null ||
                (string.Equals(cur.LeaseId, leaseId, StringComparison.Ordinal) && cur.OwnerPid == ownerPid) ||
                !isProcessAlive(cur.OwnerPid) ||
                timeProvider.GetUtcNow() >= cur.ExpiresAtUtc)
            {
                File.Delete(LeasePath);
            }
        }
        catch { }

        return Task.CompletedTask;
    }

    private static bool DefaultIsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
