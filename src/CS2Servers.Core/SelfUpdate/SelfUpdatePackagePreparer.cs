using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.Extensions;

namespace CS2Servers.Core.SelfUpdate;

public sealed record ManifestFetchResult(
    bool FromNotModifiedCache,
    SelfUpdateManifest? Manifest,
    string? ETag,
    ManifestValidationResult? Validation);

public sealed record PreparedSelfUpdatePlan(
    string RunId,
    SelfUpdateManifest Manifest,
    string StagingDirectory,
    string PackageZipPath,
    string ExtractedDirectory,
    long DownloadedBytes,
    string VerifiedSha256);

public sealed class SelfUpdatePackagePreparer
{
    public const long MinSafetyBufferBytes = 150L * 1024 * 1024;
    public const long MaxExtractedSelfUpdateBytes = 1024L * 1024 * 1024;
    public const int MaxSelfUpdateEntries = 10_000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient http;
    private readonly Func<string, long> freeSpaceProvider;

    public SelfUpdatePackagePreparer(
        HttpClient httpClient,
        Func<string, long>? freeSpaceProvider = null)
    {
        http = httpClient;
        this.freeSpaceProvider = freeSpaceProvider ?? DefaultFreeSpaceBytes;
    }

    public async Task<ManifestFetchResult> CheckManifestAsync(
        string manifestUrl,
        string installedVersion,
        UpdateChannel channel,
        TrustedPublicKeyRing keyRing,
        SelfUpdateSettingsDto settings,
        bool allowLoopbackTestChannel = false,
        CancellationToken token = default)
    {
        if (!SelfUpdateManifestValidator.IsAuthorizedPackageUrl(manifestUrl, allowLoopbackTestChannel))
            throw new InvalidDataException($"URL do canal de atualizações não autorizado: '{manifestUrl}'.");

        HttpResponseMessage? response = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
            if (!string.IsNullOrWhiteSpace(settings.CachedETag))
                req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(settings.CachedETag));

            response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode < 500 || attempt == 2)
                break;

            response.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), token).ConfigureAwait(false);
        }

        if (response is null)
            throw new HttpRequestException("Sem resposta do canal de atualizações.");

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotModified)
                return new ManifestFetchResult(true, null, settings.CachedETag, null);

            response.EnsureSuccessStatusCode();
            string? etag = response.Headers.ETag?.Tag;
            string json = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (json.Length > 1024 * 1024)
                throw new InvalidDataException("Manifesto excede tamanho máximo permitido (1 MiB).");

            var manifest = JsonSerializer.Deserialize<SelfUpdateManifest>(json, JsonOptions)
                ?? throw new InvalidDataException("Manifesto JSON nulo ou inválido.");

            var validation = SelfUpdateManifestValidator.Validate(
                manifest,
                installedVersion,
                channel,
                keyRing,
                settings.QuarantinedVersions,
                allowLoopbackTestChannel,
                isAutomaticInstall: settings.Policy == SelfUpdatePolicy.Automatic);

            return new ManifestFetchResult(false, manifest, etag, validation);
        }
    }

    public async Task<PreparedSelfUpdatePlan> PrepareAsync(
        SelfUpdateManifest manifest,
        string installedVersion,
        string installDirectory,
        string profileDirectory,
        UpdateChannel channel,
        TrustedPublicKeyRing keyRing,
        IReadOnlyCollection<string>? quarantinedVersions = null,
        bool allowLoopbackTestChannel = false,
        bool isAutomaticInstall = false,
        IProgress<double>? progressPercent = null,
        CancellationToken token = default)
    {
        // 1 & 2. Re-verify signature, schema, compatibility & quarantine strictly before touching disk
        var validation = SelfUpdateManifestValidator.Validate(
            manifest,
            installedVersion,
            channel,
            keyRing,
            quarantinedVersions,
            allowLoopbackTestChannel,
            isAutomaticInstall);

        if (!validation.IsValid)
            throw new InvalidOperationException($"Atualização rejeitada na validação: {validation.Summary}");

        // 3. Verify free disk space on both profile staging and target installation drive
        string fullInstall = Path.GetFullPath(installDirectory);
        string fullProfile = Path.GetFullPath(profileDirectory);
        string stagingRoot = Path.Combine(fullProfile, "staging", "self-update", SanitizeVersionSegment(manifest.Version));
        ArchiveSecurity.EnsureNoReparsePoints(fullProfile);
        ArchiveSecurity.EnsureNoReparsePoints(fullInstall);

        long requiredBytes = Math.Max(MinSafetyBufferBytes, manifest.PackageSizeBytes * 3L);
        long availProfile = freeSpaceProvider(fullProfile);
        long availInstall = freeSpaceProvider(fullInstall);
        if (availProfile < requiredBytes || availInstall < requiredBytes)
            throw new IOException($"Espaço livre insuficiente para preparar atualização (necessário >= {requiredBytes / (1024 * 1024)} MiB).");

        // 4. Streaming download to .part file, verifying byte length & SHA-256
        Directory.CreateDirectory(stagingRoot);
        string partPath = Path.Combine(stagingRoot, "package.zip.part");
        string zipPath = Path.Combine(stagingRoot, "package.zip");
        string extractedDir = Path.Combine(stagingRoot, "extracted");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, manifest.PackageUrl);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            if (resp.RequestMessage?.RequestUri is Uri finalUri &&
                !SelfUpdateManifestValidator.IsAuthorizedPackageUrl(finalUri.ToString(), allowLoopbackTestChannel))
            {
                throw new InvalidDataException($"Redirecionamento bloqueado para origem não autorizada: '{finalUri.Host}'.");
            }

            if (resp.Content.Headers.ContentLength is long contentLen && contentLen != manifest.PackageSizeBytes)
                throw new InvalidDataException($"Content-Length ({contentLen}) difere do tamanho declarado no manifesto ({manifest.PackageSizeBytes}).");

            await using var src = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            long totalRead = 0;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] buffer = new byte[65536];
                int n;
                while ((n = await src.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    totalRead += n;
                    if (totalRead > SelfUpdateManifestValidator.MaxSelfUpdatePackageBytes || totalRead > manifest.PackageSizeBytes)
                        throw new InvalidDataException("Pacote transferido excede o tamanho declarado.");

                    sha.AppendData(buffer, 0, n);
                    await dst.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                    if (manifest.PackageSizeBytes > 0)
                        progressPercent?.Report(Math.Round(totalRead * 100.0 / manifest.PackageSizeBytes, 1));
                }
            }

            if (totalRead != manifest.PackageSizeBytes)
                throw new InvalidDataException($"Transferência incompleta ({totalRead} de {manifest.PackageSizeBytes} bytes).");

            string actualHash = Convert.ToHexStringLower(sha.GetHashAndReset());
            if (!string.Equals(actualHash, manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 do pacote falhou (esperado {manifest.Sha256}, obtido {actualHash}).");

            if (File.Exists(zipPath)) File.Delete(zipPath);
            File.Move(partPath, zipPath, overwrite: true);

            // 5. Extract safely with Zip Slip, symlink, reparse point, and size guards
            if (Directory.Exists(extractedDir))
                Directory.Delete(extractedDir, recursive: true);

            await using (var zipStream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ArchiveSecurity.ExtractZipSafely(
                    zipStream,
                    extractedDir,
                    MaxExtractedSelfUpdateBytes,
                    MaxSelfUpdateEntries,
                    token);
            }

            // 6. Verify expected manager binary structure inside extracted root
            ValidateExtractedPackageStructure(extractedDir);

            return new PreparedSelfUpdatePlan(
                Guid.NewGuid().ToString("N")[..12],
                manifest,
                stagingRoot,
                zipPath,
                extractedDir,
                totalRead,
                actualHash);
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
    }

    public static void ValidateExtractedPackageStructure(string extractedDir)
    {
        ArchiveSecurity.EnsureNoReparsePoints(extractedDir);
        string workerExe = Path.Combine(extractedDir, "CS2Servers.Worker.exe");
        string desktopExe = Path.Combine(extractedDir, "CS2Servers.Desktop.exe");

        if (!File.Exists(workerExe) || new FileInfo(workerExe).Length == 0)
            throw new InvalidDataException("Pacote inválido: falta executável 'CS2Servers.Worker.exe'.");
        if (!File.Exists(desktopExe) || new FileInfo(desktopExe).Length == 0)
            throw new InvalidDataException("Pacote inválido: falta executável 'CS2Servers.Desktop.exe'.");
    }

    private static string SanitizeVersionSegment(string version)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return new string(version.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static long DefaultFreeSpaceBytes(string path)
    {
        string? root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrWhiteSpace(root)) return 0;
        var drive = new DriveInfo(root);
        return drive.IsReady ? drive.AvailableFreeSpace : 0;
    }
}
