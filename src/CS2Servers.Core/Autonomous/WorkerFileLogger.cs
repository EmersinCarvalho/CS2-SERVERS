using System.Text;
using CS2Servers.Core.Backups;

namespace CS2Servers.Core.Autonomous;

public sealed class WorkerFileLogger
{
    public const long DefaultMaxFileBytes = 2L * 1024 * 1024; // 2 MiB per log stream

    private readonly string logsDirectory;
    private readonly long maxFileBytes;
    private readonly object sync = new();

    public WorkerFileLogger(string profileDirectory, long maxFileBytes = DefaultMaxFileBytes)
    {
        logsDirectory = Path.Combine(Path.GetFullPath(profileDirectory), "logs");
        this.maxFileBytes = Math.Max(16 * 1024, maxFileBytes);
    }

    public string LogsDirectory => logsDirectory;
    public string WorkerLogPath => Path.Combine(logsDirectory, "worker.log");
    public string IpcLogPath => Path.Combine(logsDirectory, "ipc-diagnostics.log");

    public void LogWorker(string level, string component, string message) =>
        WriteEntry(WorkerLogPath, level, component, message);

    public void LogIpc(string level, string correlationId, string message) =>
        WriteEntry(IpcLogPath, level, $"IPC:{correlationId}", message);

    public IReadOnlyList<string> ReadWorkerTail(int maxLines = 120) => ReadTail(WorkerLogPath, maxLines);

    public IReadOnlyList<string> ReadIpcTail(int maxLines = 120) => ReadTail(IpcLogPath, maxLines);

    private void WriteEntry(string path, string level, string category, string message)
    {
        string safeMsg = BackupCrypto.SanitizeLogOrHistoryForPortableExport(message ?? "")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level.ToUpperInvariant()}] [{category}] {safeMsg}{Environment.NewLine}";

        lock (sync)
        {
            try
            {
                Directory.CreateDirectory(logsDirectory);
                if (File.Exists(path) && new FileInfo(path).Length >= maxFileBytes)
                {
                    File.Move(path, path + ".bak", overwrite: true);
                }
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
            catch
            {
            }
        }
    }

    private IReadOnlyList<string> ReadTail(string path, int maxLines)
    {
        lock (sync)
        {
            if (!File.Exists(path)) return [];
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                var lines = new List<string>();
                while (sr.ReadLine() is { } line)
                {
                    lines.Add(line);
                }
                if (lines.Count <= maxLines) return lines;
                return lines.Skip(lines.Count - maxLines).ToArray();
            }
            catch
            {
                return [];
            }
        }
    }
}
