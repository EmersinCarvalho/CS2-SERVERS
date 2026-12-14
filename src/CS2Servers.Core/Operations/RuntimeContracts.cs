using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text;

namespace CS2Servers.Core.Operations;

public enum InstanceLifecycleState
{
    Unknown,
    Stopped,
    StartRequested,
    ProcessCreated,
    Ready,
    Stopping,
    Failed,
    ExternalConflict
}

public enum ManagerCloseChoice
{
    StopServers,
    KeepServersRunning,
    Cancel
}

public sealed record InstanceRuntimeSnapshot(
    string InstanceId,
    InstanceLifecycleState State,
    string StatusLabel,
    string Message,
    Guid? RunId,
    long Generation,
    int? ProcessId,
    DateTimeOffset? StartedAtUtc,
    int? ConfirmedPort,
    int? ConfirmedSlots,
    bool IsIdentityConfirmed,
    bool HasSlotMismatch,
    string? ErrorMessage)
{
    public static InstanceRuntimeSnapshot Initial(string instanceId) => new(
        instanceId,
        InstanceLifecycleState.Stopped,
        "Parado",
        "Instância parada.",
        null,
        0,
        null,
        null,
        null,
        null,
        false,
        false,
        null);
}

public sealed record PersistedRunRecord(
    string InstanceId,
    Guid RunId,
    int ProcessId,
    DateTimeOffset ProcessStartTimeUtc,
    string ExecutablePath,
    int Port,
    DateTimeOffset StartedAtUtc);

public sealed record ProcessIdentityInfo(
    int ProcessId,
    DateTimeOffset StartTimeUtc,
    string? ExecutablePath);

public sealed record ProcessResourceMetrics(
    TimeSpan TotalProcessorTime,
    long PrivateMemoryBytes,
    long WorkingSetBytes);

public interface IManagedProcess : IAsyncDisposable
{
    int ProcessId { get; }
    DateTimeOffset StartTimeUtc { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    event Action<string, bool>? OutputLineReceived;
    event Action<int?>? Exited;
    Task<bool> TryWriteLineAsync(string line, CancellationToken token = default);
    void KillTree();
    Task WaitForExitAsync(CancellationToken token = default);
    ProcessResourceMetrics? TryReadMetrics();
    void Detach() { }
}

public interface IManagedProcessLauncher
{
    IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments);
}

public interface IPortProbe
{
    bool IsPortInUse(int port);
}

public interface IProcessInspector
{
    ProcessIdentityInfo? TryGetProcess(int pid);
    IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string processNameWithoutExtension);
}

public sealed class SystemPortProbe : IPortProbe
{
    public bool IsPortInUse(int port)
    {
        var ip = IPGlobalProperties.GetIPGlobalProperties();
        return ip.GetActiveUdpListeners().Any(ep => ep.Port == port)
            || ip.GetActiveTcpListeners().Any(ep => ep.Port == port);
    }
}

public sealed class SystemProcessInspector : IProcessInspector
{
    public ProcessIdentityInfo? TryGetProcess(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return null;
            return ReadInfo(proc);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string processNameWithoutExtension)
    {
        var list = new List<ProcessIdentityInfo>();
        foreach (var proc in Process.GetProcessesByName(processNameWithoutExtension))
        {
            using (proc)
            {
                var info = ReadInfo(proc);
                if (info is not null) list.Add(info);
            }
        }
        return list;
    }

    private static ProcessIdentityInfo? ReadInfo(Process proc)
    {
        try
        {
            if (proc.HasExited) return null;
            DateTimeOffset startUtc = proc.StartTime.ToUniversalTime();
            string? path = null;
            try { path = proc.MainModule?.FileName; }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
            return new ProcessIdentityInfo(proc.Id, startUtc, path);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}

public sealed class SystemManagedProcessLauncher : IManagedProcessLauncher
{
    public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo(executablePath)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in arguments)
            info.ArgumentList.Add(arg);

        var process = Process.Start(info) ?? throw new IOException("Não foi possível iniciar o processo do servidor.");
        return new SystemManagedProcess(process);
    }

    private sealed class SystemManagedProcess : IManagedProcess
    {
        private readonly Process process;
        private readonly Task drainTask;
        private int exitNotified;
        private int detached;

        public int ProcessId { get; }
        public DateTimeOffset StartTimeUtc { get; }
        public bool HasExited
        {
            get
            {
                try { return process.HasExited; }
                catch (InvalidOperationException) { return true; }
            }
        }

        public int? ExitCode
        {
            get
            {
                try { return process.HasExited ? process.ExitCode : null; }
                catch (InvalidOperationException) { return null; }
            }
        }

        public event Action<string, bool>? OutputLineReceived;
        public event Action<int?>? Exited;

        public SystemManagedProcess(Process process)
        {
            this.process = process;
            ProcessId = process.Id;
            StartTimeUtc = SafeStartTime(process);
            process.EnableRaisingEvents = true;
            var stdout = ProcessRunner.DrainAsync(process.StandardOutput, line =>
            {
                if (Volatile.Read(ref detached) == 0)
                    OutputLineReceived?.Invoke(line, false);
            });
            var stderr = ProcessRunner.DrainAsync(process.StandardError, line =>
            {
                if (Volatile.Read(ref detached) == 0)
                    OutputLineReceived?.Invoke(line, true);
            });
            drainTask = Task.Run(async () =>
            {
                try { await Task.WhenAll(stdout, stderr); }
                catch { }
            });

            process.Exited += async (_, _) =>
            {
                if (Volatile.Read(ref detached) != 0) return;
                try { await drainTask; } catch { }
                if (Volatile.Read(ref detached) == 0 && Interlocked.Exchange(ref exitNotified, 1) == 0)
                    Exited?.Invoke(ExitCode);
            };

            if (process.HasExited)
            {
                _ = Task.Run(async () =>
                {
                    if (Volatile.Read(ref detached) != 0) return;
                    try { await drainTask; } catch { }
                    if (Volatile.Read(ref detached) == 0 && Interlocked.Exchange(ref exitNotified, 1) == 0)
                        Exited?.Invoke(ExitCode);
                });
            }
        }

        private static DateTimeOffset SafeStartTime(Process p)
        {
            try { return p.StartTime.ToUniversalTime(); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                return DateTimeOffset.UtcNow;
            }
        }

        public async Task<bool> TryWriteLineAsync(string line, CancellationToken token = default)
        {
            try
            {
                if (HasExited) return false;
                await process.StandardInput.WriteLineAsync(line.AsMemory(), token);
                await process.StandardInput.FlushAsync(token);
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                return false;
            }
        }

        public void KillTree()
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
        }

        public async Task WaitForExitAsync(CancellationToken token = default)
        {
            try { await process.WaitForExitAsync(token); }
            catch (InvalidOperationException) { }
            await drainTask.WaitAsync(token);
        }

        public ProcessResourceMetrics? TryReadMetrics()
        {
            try
            {
                process.Refresh();
                if (process.HasExited) return null;
                return new ProcessResourceMetrics(
                    process.TotalProcessorTime,
                    process.PrivateMemorySize64,
                    process.WorkingSet64);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                return null;
            }
        }

        public void Detach()
        {
            Interlocked.Exchange(ref detached, 1);
            try { process.EnableRaisingEvents = false; } catch { }
        }

        public async ValueTask DisposeAsync()
        {
            if (Volatile.Read(ref detached) == 0)
            {
                try { await drainTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
            process.Dispose();
        }
    }
}
