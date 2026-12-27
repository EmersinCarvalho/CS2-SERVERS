using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using CS2Servers.Core.Extensions;

namespace CS2Servers.Core.Operations;

public sealed record InstallResult(DateTimeOffset Started, DateTimeOffset Finished, string Status, string Message);

public sealed record InstallationInspection(
    string Root,
    bool IsPreparedV2Root,
    bool SteamCmdPresent,
    bool Cs2ExecutablePresent,
    bool ManifestValid,
    string? BuildId,
    long AvailableFreeBytes,
    long RequiredFreeBytes,
    string OperationStatus,
    bool IsBaseVerified);

public sealed class Installation
{
    public const long FreshInstallRequiredBytes = 80L * 1024 * 1024 * 1024;
    public const long UpdateRequiredBytes = 10L * 1024 * 1024 * 1024;

    private static readonly HttpClient SharedDownloadHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromMinutes(3)
    };

    public string Root { get; }
    public string SteamDirectory => Path.Combine(Root, "steamcmd");
    public string BaseDirectory => Path.Combine(Root, "cs2-base");
    public string Executable => Path.Combine(BaseDirectory, "game", "bin", "win64", "cs2.exe");
    public string ManifestPath => Path.Combine(BaseDirectory, "steamapps", "appmanifest_730.acf");
    public string HistoryPath => Path.Combine(Root, "history.json");
    public string OperationPath => Path.Combine(Root, "operation.json");
    public string MaintenanceLockPath => Path.Combine(Root, "maintenance.lock");

    private readonly IProcessRunner runner;
    private readonly Func<string, long> freeSpaceProvider;

    internal IProcessRunner Runner => runner;
    internal Func<string, long> FreeSpaceProvider => freeSpaceProvider;

    public Installation(string root, IProcessRunner? runner = null, Func<string, long>? freeSpaceProvider = null)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) || root.StartsWith(@"\"))
            throw new IOException("Escolha um diretório local absoluto.");
        Root = Path.GetFullPath(root.Trim()).TrimEnd(Path.DirectorySeparatorChar);
        if (Root == Path.GetPathRoot(Root)?.TrimEnd(Path.DirectorySeparatorChar))
            throw new IOException("Escolha uma subpasta própria para a V2.");
        for (var parent = new DirectoryInfo(Root); parent is not null; parent = parent.Parent)
            if (parent.Exists && parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("O diretório de instalação não pode atravessar ligações de diretório.");

        this.runner = runner ?? new ProcessRunner();
        this.freeSpaceProvider = freeSpaceProvider ?? (path => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace);
    }

    public static Installation? TryCreate(string root, out string? error, IProcessRunner? runner = null, Func<string, long>? freeSpaceProvider = null)
    {
        try
        {
            error = null;
            return new Installation(root, runner, freeSpaceProvider);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex is IOException ? ex.Message : "Caminho de instalação inválido.";
            return null;
        }
    }

    public BasePathSafetyAssessment AssessSafety() => BasePathSafetyValidator.Assess(Root);

    public void PrepareRoot()
    {
        // A selected existing nonempty directory is only prepared if confirmed V2 or strictly recognized V2 residuals.
        var safety = BasePathSafetyValidator.Assess(Root);
        if (!safety.CanPrepareWithUserConsent)
            throw new IOException(safety.Message);

        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, BasePathSafetyValidator.V2MarkerFileName), "1");
        if (!File.Exists(MaintenanceLockPath))
        {
            using var _ = new FileStream(MaintenanceLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        }
    }

    public FileStream AcquireMaintenance()
    {
        Directory.CreateDirectory(Root);
        return new(MaintenanceLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public FileStream AcquireRuntime()
    {
        if (!File.Exists(MaintenanceLockPath))
            throw new IOException("A instalação da base CS2 ainda não foi preparada.");
        return new(MaintenanceLockPath, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    public string GetInstanceMaintenanceLockPath(string instanceId)
    {
        string safe = string.Concat(instanceId.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        return Path.Combine(Root, "instances", safe, "instance-maintenance.lock");
    }

    public FileStream AcquireInstanceMaintenance(string instanceId)
    {
        string lockPath = GetInstanceMaintenanceLockPath(instanceId);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        return new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public FileStream AcquireInstanceRuntime(string instanceId)
    {
        string lockPath = GetInstanceMaintenanceLockPath(instanceId);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        if (!File.Exists(lockPath))
        {
            using var _ = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        }
        return new(lockPath, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    public async Task<IReadOnlyList<InstallResult>> HistoryAsync()
    {
        if (!File.Exists(HistoryPath)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<InstallResult>>(await File.ReadAllTextAsync(HistoryPath)) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }

    public async Task<string> StatusAsync()
    {
        if (!File.Exists(OperationPath))
            return "Instalação ainda não verificada.";

        string text = await File.ReadAllTextAsync(OperationPath);
        if (text.StartsWith("Em curso", StringComparison.Ordinal) && !IsMaintenanceLocked())
            return "Operação anterior interrompida. A base necessita de nova verificação.";
        return text;
    }

    public async Task<InstallationInspection> InspectAsync(CancellationToken token = default)
    {
        bool prepared = File.Exists(Path.Combine(Root, ".cs2servers-v2"));
        string steam = Path.Combine(SteamDirectory, "steamcmd.exe");
        bool steamReady = File.Exists(steam) && new FileInfo(steam).Length > 0;
        bool exeReady = File.Exists(Executable) && new FileInfo(Executable).Length > 0;
        var (manifestValid, buildId) = await ReadManifestAsync(token);
        long freeBytes = SafeFreeSpaceBytes();
        long requiredBytes = ComputeRequiredFreeBytes(exeReady && manifestValid);
        string opStatus = await StatusAsync();
        bool isV1 = BasePathSafetyValidator.IsV1Path(Root);
        bool verified = !isV1 && prepared && steamReady && exeReady && manifestValid
            && opStatus.StartsWith("Concluída", StringComparison.Ordinal);

        return new InstallationInspection(
            Root, prepared, steamReady, exeReady, manifestValid, buildId,
            freeBytes, requiredBytes, opStatus, verified);
    }

    public bool IsMaintenanceLocked()
    {
        if (!File.Exists(MaintenanceLockPath)) return false;
        try
        {
            using var _ = new FileStream(MaintenanceLockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private long SafeFreeSpaceBytes()
    {
        try { return freeSpaceProvider(Root); }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return 0; }
    }

    private long ComputeRequiredFreeBytes(bool isVerifiedUpdate)
    {
        if (isVerifiedUpdate)
            return UpdateRequiredBytes;

        long existingPartial = 0;
        if (Directory.Exists(BaseDirectory))
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(BaseDirectory, "*", SearchOption.AllDirectories))
                    existingPartial += new FileInfo(file).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        long remaining = FreshInstallRequiredBytes - existingPartial;
        return Math.Max(UpdateRequiredBytes, remaining);
    }

    private async Task<(bool Valid, string? BuildId)> ReadManifestAsync(CancellationToken token)
    {
        if (!File.Exists(ManifestPath)) return (false, null);
        try
        {
            string content = await File.ReadAllTextAsync(ManifestPath, token);
            var appIdMatch = Regex.Match(content, "\"appid\"\\s+\"([0-9]+)\"", RegexOptions.IgnoreCase);
            if (appIdMatch.Success && !string.Equals(appIdMatch.Groups[1].Value, "730", StringComparison.Ordinal))
                return (false, null);

            var buildMatch = Regex.Match(content, "\"buildid\"\\s+\"([1-9][0-9]*)\"", RegexOptions.IgnoreCase);
            if (!buildMatch.Success) return (false, null);
            var flagsMatch = Regex.Match(content, "\"StateFlags\"\\s+\"([0-9]+)\"", RegexOptions.IgnoreCase);
            if (flagsMatch.Success && flagsMatch.Groups[1].Value != "4")
                return (false, buildMatch.Groups[1].Value);
            return (true, buildMatch.Groups[1].Value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, null);
        }
    }

    private async Task StateAsync(string text)
    {
        await File.WriteAllTextAsync(OperationPath + ".tmp", text);
        File.Move(OperationPath + ".tmp", OperationPath, true);
    }

    public Task<InstallResult> InstallAsync(IProgress<string>? progress, CancellationToken token) =>
        InstallAsync(progress, token, acquireMaintenanceLock: true);

    public async Task<InstallResult> InstallAsync(IProgress<string>? progress, CancellationToken token, bool acquireMaintenanceLock)
    {
        PrepareRoot();
        await using var gate = acquireMaintenanceLock ? AcquireMaintenance() : null;
        var started = DateTimeOffset.UtcNow;
        await StateAsync("Em curso. Se o gestor tiver sido fechado, a base deve ser verificada novamente.");
        string status = "Falha", message = "A base necessita de verificação.";
        try
        {
            var (existingManifestValid, _) = await ReadManifestAsync(token);
            bool isUpdate = File.Exists(Executable) && new FileInfo(Executable).Length > 0 && existingManifestValid;
            long requiredBytes = ComputeRequiredFreeBytes(isUpdate);
            long availableBytes = freeSpaceProvider(Root);
            if (availableBytes < requiredBytes)
            {
                long requiredGiB = (long)Math.Ceiling(requiredBytes / (1024.0 * 1024 * 1024));
                throw new IOException($"São necessários {requiredGiB} GiB livres para preparar ou atualizar a base.");
            }

            Directory.CreateDirectory(SteamDirectory);
            Directory.CreateDirectory(BaseDirectory);
            string steam = Path.Combine(SteamDirectory, "steamcmd.exe");
            if (!File.Exists(steam) || new FileInfo(steam).Length == 0)
            {
                progress?.Report("A transferir e preparar SteamCMD…");
                byte[] zip = await SharedDownloadHttp.GetByteArrayAsync("https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip", token);
                using var ms = new MemoryStream(zip);
                ArchiveSecurity.ExtractZipSafely(ms, SteamDirectory, maxExtractedBytes: 64L * 1024 * 1024, maxEntries: 64, token: token);
            }
            if (!File.Exists(steam) || new FileInfo(steam).Length == 0) throw new IOException("SteamCMD ausente.");

            bool success = false;
            string? steamErrorCode = null;
            progress?.Report("SteamCMD a verificar e instalar a base CS2…");
            int code = await runner.RunAsync(steam, SteamDirectory,
                ["+@ShutdownOnFailedCommand", "1", "+@NoPromptForPassword", "1", "+force_install_dir", BaseDirectory, "+login", "anonymous", "+app_update", "730", "validate", "+quit"],
                line =>
                {
                    if (line.Contains("Success! App '730' fully installed", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Success! App '730' already up to date", StringComparison.OrdinalIgnoreCase))
                        success = true;

                    var errorMatch = Regex.Match(line, @"\b(0x[0-9a-fA-F]+)\b");
                    if (errorMatch.Success && line.Contains("Error", StringComparison.OrdinalIgnoreCase))
                        steamErrorCode = errorMatch.Groups[1].Value;

                    // Report only numeric progress and phase, never arbitrary command output.
                    var match = Regex.Match(line, @"\bprogress:\s*([0-9.]+)", RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        var phaseMatch = Regex.Match(line, @"\b(downloading|validating|verifying|preallocating|reconfiguring|committing)\b", RegexOptions.IgnoreCase);
                        string phase = (phaseMatch.Success ? phaseMatch.Groups[1].Value.ToLowerInvariant() : "") switch
                        {
                            "downloading" => "a transferir",
                            "validating" or "verifying" => "a validar",
                            "preallocating" => "a preparar espaço",
                            "reconfiguring" => "a configurar",
                            "committing" => "a concluir",
                            _ => "em curso"
                        };
                        progress?.Report($"SteamCMD {phase}: {match.Groups[1].Value}%");
                    }
                }, token);

            var (manifestValid, buildId) = await ReadManifestAsync(token);
            if (code != 0 || !success || !File.Exists(Executable) || new FileInfo(Executable).Length == 0 || !manifestValid)
            {
                string detail = steamErrorCode is not null ? $" (código SteamCMD {steamErrorCode})" : code != 0 ? $" (código de saída {code})" : "";
                throw new IOException($"SteamCMD não confirmou uma instalação completa com executável e manifesto{detail}.");
            }
            status = "Concluída";
            message = buildId is not null ? $"Base verificada pelo SteamCMD (build {buildId})." : "Base verificada pelo SteamCMD.";
        }
        catch (OperationCanceledException)
        {
            status = "Cancelada";
            message = "Operação cancelada. Base parcial ou anterior exige nova verificação.";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            message = ex is IOException ? ex.Message : "Falha na preparação ou execução do SteamCMD. Tente verificar novamente.";
        }

        var result = new InstallResult(started, DateTimeOffset.UtcNow, status, message);
        await StateAsync(status + " — " + message);
        var history = (await HistoryAsync()).TakeLast(99).Append(result).ToArray();
        await File.WriteAllTextAsync(HistoryPath + ".tmp", JsonSerializer.Serialize(history));
        File.Move(HistoryPath + ".tmp", HistoryPath, true);
        progress?.Report(status + " — " + message);
        return result;
    }

    public async Task<InstallResult> SelfUpdateSteamCmdAsync(
        IProgress<string>? progress = null,
        CancellationToken token = default,
        bool acquireMaintenanceLock = true)
    {
        PrepareRoot();
        await using var gate = acquireMaintenanceLock ? AcquireMaintenance() : null;
        var started = DateTimeOffset.UtcNow;
        string status = "Falha", message = "Falha ao verificar ou atualizar o SteamCMD.";
        try
        {
            ArchiveSecurity.EnsureNoReparsePoints(SteamDirectory);
            Directory.CreateDirectory(SteamDirectory);
            string steam = Path.Combine(SteamDirectory, "steamcmd.exe");
            if (!File.Exists(steam) || new FileInfo(steam).Length == 0)
            {
                progress?.Report("A transferir SteamCMD oficial da Valve…");
                byte[] zip = await SharedDownloadHttp.GetByteArrayAsync("https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip", token);
                using var ms = new MemoryStream(zip);
                ArchiveSecurity.ExtractZipSafely(ms, SteamDirectory, maxExtractedBytes: 64L * 1024 * 1024, maxEntries: 64, token: token);
            }

            if (!File.Exists(steam) || new FileInfo(steam).Length == 0)
                throw new IOException("Executável steamcmd.exe ausente após preparação.");

            progress?.Report("A verificar auto-atualização oficial do SteamCMD…");
            int code = await runner.RunAsync(
                steam,
                SteamDirectory,
                ["+@ShutdownOnFailedCommand", "1", "+@NoPromptForPassword", "1", "+quit"],
                line =>
                {
                    if (!string.IsNullOrWhiteSpace(line) &&
                        (line.Contains("Updating", StringComparison.OrdinalIgnoreCase) ||
                         line.Contains("Checking", StringComparison.OrdinalIgnoreCase) ||
                         line.Contains("Verifying", StringComparison.OrdinalIgnoreCase)))
                    {
                        progress?.Report($"SteamCMD: {line.Trim()}");
                    }
                },
                token);

            if (code != 0 || !File.Exists(steam) || new FileInfo(steam).Length == 0)
                throw new IOException($"SteamCMD terminou com código {code} durante a auto-atualização.");

            status = "Concluída";
            message = "SteamCMD verificado e atualizado pela fonte oficial da Valve.";
        }
        catch (OperationCanceledException)
        {
            status = "Cancelada";
            message = "Atualização do SteamCMD cancelada.";
            throw;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            message = ex is IOException ? ex.Message : $"Falha na atualização do SteamCMD ({ex.Message}).";
        }

        var result = new InstallResult(started, DateTimeOffset.UtcNow, status, message);
        var history = (await HistoryAsync()).TakeLast(99).Append(result).ToArray();
        await File.WriteAllTextAsync(HistoryPath + ".tmp", JsonSerializer.Serialize(history));
        File.Move(HistoryPath + ".tmp", HistoryPath, true);
        progress?.Report(status + " — " + message);
        return result;
    }
}
