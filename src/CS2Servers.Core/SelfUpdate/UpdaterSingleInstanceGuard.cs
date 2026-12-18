using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CS2Servers.Core.SelfUpdate;

public sealed record UpdaterLockMetadata(
    int Pid,
    string ProfileDirectory,
    string InstallDirectory,
    string? TargetVersion,
    DateTimeOffset StartedAtUtc);

public sealed class UpdaterSingleInstanceGuard : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string profileDirectory;
    private readonly Mutex mutex;
    private readonly FileStream lockStream;
    private bool disposed;

    private UpdaterSingleInstanceGuard(string profileDirectory, Mutex mutex, FileStream lockStream, UpdaterLockMetadata metadata)
    {
        this.profileDirectory = profileDirectory;
        this.mutex = mutex;
        this.lockStream = lockStream;
        Metadata = metadata;
    }

    public UpdaterLockMetadata Metadata { get; }

    public static string GetLockPath(string profileDirectory) =>
        Path.Combine(Path.GetFullPath(profileDirectory), "updater.lock");

    public static string BuildMutexName(string profileDirectory)
    {
        string normalized = Path.GetFullPath(profileDirectory).TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $@"Local\CS2ServersV2_Updater_{Convert.ToHexString(hash)[..16].ToLowerInvariant()}";
    }

    public static UpdaterSingleInstanceGuard Acquire(
        string profileDirectory,
        string installDirectory,
        string? targetVersion = null)
    {
        string fullProf = Path.GetFullPath(profileDirectory);
        string fullInst = Path.GetFullPath(installDirectory);
        Directory.CreateDirectory(fullProf);

        Mutex? mtx = null;
        FileStream? fs = null;
        try
        {
            mtx = new Mutex(initiallyOwned: true, BuildMutexName(fullProf), out bool created);
            if (!created)
            {
                bool acquired = false;
                try { acquired = mtx.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                {
                    mtx.Dispose();
                    throw new IOException("Já existe outra instância de CS2Servers.Updater em execução.");
                }
            }

            string lockPath = GetLockPath(fullProf);
            fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            using var proc = Process.GetCurrentProcess();
            var meta = new UpdaterLockMetadata(proc.Id, fullProf, fullInst, targetVersion, DateTimeOffset.UtcNow);
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(meta, JsonOptions));
            fs.SetLength(0);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush();

            return new UpdaterSingleInstanceGuard(fullProf, mtx, fs, meta);
        }
        catch
        {
            fs?.Dispose();
            if (mtx is not null)
            {
                try { mtx.ReleaseMutex(); } catch { }
                mtx.Dispose();
            }
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { lockStream.Dispose(); } catch { }
        try { File.Delete(GetLockPath(profileDirectory)); } catch { }
        try { mutex.ReleaseMutex(); } catch { }
        try { mutex.Dispose(); } catch { }
    }
}
