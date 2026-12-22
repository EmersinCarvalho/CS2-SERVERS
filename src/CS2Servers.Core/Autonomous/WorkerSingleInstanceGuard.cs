using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CS2Servers.Contracts;
using CS2Servers.Core.Maintenance;

namespace CS2Servers.Core.Autonomous;

public sealed class WorkerSingleInstanceGuard : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string profileDirectory;
    private readonly string? installationRoot;
    private readonly Mutex? profileMutex;
    private readonly FileStream? profileLockStream;
    private readonly Mutex? baseMutex;
    private readonly FileStream? baseLockStream;
    private bool disposed;

    private WorkerSingleInstanceGuard(
        string profileDirectory,
        string? installationRoot,
        WorkerLockMetadata metadata,
        Mutex? profileMutex,
        FileStream? profileLockStream,
        Mutex? baseMutex,
        FileStream? baseLockStream)
    {
        this.profileDirectory = profileDirectory;
        this.installationRoot = installationRoot;
        Metadata = metadata;
        this.profileMutex = profileMutex;
        this.profileLockStream = profileLockStream;
        this.baseMutex = baseMutex;
        this.baseLockStream = baseLockStream;
    }

    public WorkerLockMetadata Metadata { get; }

    public static string GetProfileLockPath(string profileDirectory) =>
        Path.Combine(Path.GetFullPath(profileDirectory), "worker.lock");

    public static string GetBaseLockPath(string installationRoot) =>
        Path.Combine(Path.GetFullPath(installationRoot), "worker-base.lock");

    public static (string UserSid, string AccountName) ResolveCurrentWindowsIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            using var id = WindowsIdentity.GetCurrent();
            string sid = id.User?.Value ?? Environment.UserName;
            string name = id.Name ?? $"{Environment.UserDomainName}\\{Environment.UserName}";
            return (sid, name);
        }
        return (Environment.UserName, Environment.UserName);
    }

    public static WorkerSingleInstanceGuard Acquire(
        string profileDirectory,
        string? installationRoot,
        string version,
        out string? failureReason)
    {
        string fullProfile = Path.GetFullPath(profileDirectory);
        Directory.CreateDirectory(fullProfile);
        var (userSid, accountName) = ResolveCurrentWindowsIdentity();

        string? canonicalBase = null;
        if (!string.IsNullOrWhiteSpace(installationRoot) &&
            BasePathNormalizer.TryNormalize(installationRoot, out var norm, out _) &&
            norm is not null)
        {
            canonicalBase = norm.CanonicalKey;
        }

        string cmdPipe = IpcProtocol.BuildCommandPipeName(fullProfile, userSid);
        string evtPipe = IpcProtocol.BuildEventPipeName(fullProfile, userSid);
        using var proc = Process.GetCurrentProcess();

        var metadata = new WorkerLockMetadata(
            proc.Id,
            proc.SessionId,
            version,
            fullProfile,
            canonicalBase ?? (installationRoot ?? ""),
            cmdPipe,
            evtPipe,
            userSid,
            accountName,
            DateTimeOffset.UtcNow);

        Mutex? pMutex = null;
        FileStream? pLock = null;
        Mutex? bMutex = null;
        FileStream? bLock = null;

        try
        {
            string pMutexName = IpcProtocol.BuildProfileMutexName(fullProfile, userSid);
            pMutex = new Mutex(initiallyOwned: true, pMutexName, out bool createdProfileMutex);
            if (!createdProfileMutex)
            {
                bool acquired = false;
                try { acquired = pMutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                {
                    pMutex.Dispose();
                    failureReason = $"Já existe outro Worker ativo para o perfil '{fullProfile}'.";
                    throw new IOException(failureReason);
                }
            }

            string pLockPath = GetProfileLockPath(fullProfile);
            try
            {
                // Exclusive writer with FileShare.Read lets Desktop inspect metadata without taking ownership.
                pLock = new FileStream(pLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (IOException)
            {
                failureReason = $"Ficheiro de lock '{pLockPath}' já detido por outro Worker em execução.";
                throw new IOException(failureReason);
            }

            if (!string.IsNullOrWhiteSpace(installationRoot) &&
                !string.IsNullOrWhiteSpace(canonicalBase) &&
                !CS2Servers.Core.Operations.BasePathSafetyValidator.IsV1Path(installationRoot))
            {
                Directory.CreateDirectory(installationRoot);
                string bMutexName = IpcProtocol.BuildBaseMutexName(canonicalBase);
                bMutex = new Mutex(initiallyOwned: true, bMutexName, out bool createdBaseMutex);
                if (!createdBaseMutex)
                {
                    bool acquiredBase = false;
                    try { acquiredBase = bMutex.WaitOne(0); } catch (AbandonedMutexException) { acquiredBase = true; }
                    if (!acquiredBase)
                    {
                        bMutex.Dispose();
                        bMutex = null;
                        failureReason = $"A base CS2 física '{canonicalBase}' já está a ser administrada por outra instância do Worker.";
                        throw new IOException(failureReason);
                    }
                }

                string bLockPath = GetBaseLockPath(installationRoot);
                try
                {
                    bLock = new FileStream(bLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                }
                catch (IOException)
                {
                    failureReason = $"A base CS2 física '{canonicalBase}' já detém um lease exclusivo ativo ({bLockPath}).";
                    throw new IOException(failureReason);
                }

                WriteMetadataToStream(bLock, metadata);
            }

            WriteMetadataToStream(pLock, metadata);
            failureReason = null;
            return new WorkerSingleInstanceGuard(fullProfile, installationRoot, metadata, pMutex, pLock, bMutex, bLock);
        }
        catch
        {
            bLock?.Dispose();
            if (bMutex is not null)
            {
                try { bMutex.ReleaseMutex(); } catch { }
                bMutex.Dispose();
            }
            pLock?.Dispose();
            if (pMutex is not null)
            {
                try { pMutex.ReleaseMutex(); } catch { }
                pMutex.Dispose();
            }
            throw;
        }
    }

    public static WorkerLockMetadata? TryReadActiveLockMetadata(string profileDirectory)
    {
        string path = GetProfileLockPath(profileDirectory);
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string json = sr.ReadToEnd();
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<WorkerLockMetadata>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static bool IsLockActivelyHeld(string lockFilePath)
    {
        if (!File.Exists(lockFilePath)) return false;
        try
        {
            using var fs = new FileStream(lockFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static void WriteMetadataToStream(FileStream stream, WorkerLockMetadata metadata)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(metadata, JsonOptions));
        stream.SetLength(0);
        stream.Seek(0, SeekOrigin.Begin);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        try { baseLockStream?.Dispose(); } catch { }
        if (baseLockStream is not null && !string.IsNullOrWhiteSpace(installationRoot))
        {
            try { File.Delete(GetBaseLockPath(installationRoot)); } catch { }
        }
        if (baseMutex is not null)
        {
            try { baseMutex.ReleaseMutex(); } catch { }
            baseMutex.Dispose();
        }

        try { profileLockStream?.Dispose(); } catch { }
        try { File.Delete(GetProfileLockPath(profileDirectory)); } catch { }
        if (profileMutex is not null)
        {
            try { profileMutex.ReleaseMutex(); } catch { }
            profileMutex.Dispose();
        }
    }
}
