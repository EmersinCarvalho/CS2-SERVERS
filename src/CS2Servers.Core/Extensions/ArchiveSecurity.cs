using System.IO.Compression;
using System.Security.Cryptography;

namespace CS2Servers.Core.Extensions;

public static class ArchiveSecurity
{
    public const long DefaultMaxDownloadBytes = 150L * 1024 * 1024;
    public const long DefaultMaxExtractedBytes = 300L * 1024 * 1024;
    public const int DefaultMaxEntries = 5000;

    private static readonly HashSet<string> AllowedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "mms.alliedmods.net",
        "sourcemm.net",
        "www.sourcemm.net",
        "metamodsource.net",
        "www.metamodsource.net"
    };

    public static Uri ValidateOfficialHttpsUri(string url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Apenas endereços HTTPS oficiais são permitidos.");

        if (!AllowedDownloadHosts.Contains(uri.Host))
            throw new InvalidDataException($"Origem '{uri.Host}' não pertence aos repositórios oficiais suportados.");

        return uri;
    }

    public static void EnsureNoReparsePoints(string path)
    {
        string full = Path.GetFullPath(path);
        if (File.Exists(full) && File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Operação bloqueada: ficheiro reparse point detetado em '{Path.GetFileName(full)}'.");
        for (var dir = new DirectoryInfo(full); dir is not null; dir = dir.Parent)
        {
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Operação bloqueada: ligação simbólica ou reparse point detetado em '{dir.Name}'.");
        }
    }

    public static async Task<byte[]> DownloadValidatedBytesAsync(
        HttpClient http,
        string url,
        string? expectedSha256,
        long maxBytes = DefaultMaxDownloadBytes,
        CancellationToken token = default)
    {
        var uri = ValidateOfficialHttpsUri(url);
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();

        if (response.RequestMessage?.RequestUri is Uri finalUri && !AllowedDownloadHosts.Contains(finalUri.Host))
            throw new InvalidDataException($"Redirecionamento bloqueado para origem não autorizada: '{finalUri.Host}'.");

        if (response.Content.Headers.ContentLength is long len && len > maxBytes)
            throw new InvalidDataException($"O pacote excede o limite de transferência ({maxBytes / (1024 * 1024)} MiB).");

        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[65536];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, token)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"Transferência abortada: excedeu {maxBytes / (1024 * 1024)} MiB.");
            ms.Write(buffer, 0, read);
        }

        byte[] data = ms.ToArray();
        VerifySha256(data, expectedSha256);
        return data;
    }

    public static void VerifySha256(byte[] data, string? expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256)) return;
        string cleanExpected = expectedSha256.Trim();
        if (cleanExpected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            cleanExpected = cleanExpected["sha256:".Length..];

        string actual = Convert.ToHexStringLower(SHA256.HashData(data));
        if (!string.Equals(actual, cleanExpected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Verificação SHA-256 falhou: o pacote transferido não corresponde à assinatura oficial.");
    }

    public static void ExtractZipSafely(
        Stream zipStream,
        string destinationDirectory,
        long maxExtractedBytes = DefaultMaxExtractedBytes,
        int maxEntries = DefaultMaxEntries,
        CancellationToken token = default)
    {
        string destFull = Path.GetFullPath(destinationDirectory);
        EnsureNoReparsePoints(destFull);
        Directory.CreateDirectory(destFull);
        string destPrefix = destFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > maxEntries)
            throw new InvalidDataException($"O arquivo ZIP excede o limite de {maxEntries} entradas.");

        long totalExtracted = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();

            string rawName = entry.FullName;
            if (string.IsNullOrWhiteSpace(rawName) || rawName.Contains('\0'))
                throw new InvalidDataException("Entrada ZIP com caminho inválido.");

            // Reject UNIX symlinks (mode 0120000 = 0xA000) or reparse attributes
            int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixMode == 0xA000)
                throw new InvalidDataException($"Ligação simbólica recusada no arquivo ZIP: '{rawName}'.");

            if (rawName.StartsWith('/') || rawName.StartsWith('\\') || rawName.Contains(':'))
                throw new InvalidDataException($"Caminho absoluto ou drive recusado no ZIP: '{rawName}'.");

            string normalized = rawName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            var segments = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s is "." or ".."))
                throw new InvalidDataException($"Tentativa de travessia de caminho recusada no ZIP: '{rawName}'.");

            if (rawName.EndsWith('/') || rawName.EndsWith('\\'))
            {
                if (segments.Length > 0)
                {
                    string dirTarget = Path.GetFullPath(Path.Combine([destFull, .. segments]));
                    if (!dirTarget.StartsWith(destPrefix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Caminho fora do diretório de destino: '{rawName}'.");
                    Directory.CreateDirectory(dirTarget);
                }
                continue;
            }

            if (segments.Length == 0) continue;

            string fileTarget = Path.GetFullPath(Path.Combine([destFull, .. segments]));
            if (!fileTarget.StartsWith(destPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Zip Slip bloqueado: '{rawName}'.");

            if (entry.Length < 0 || totalExtracted + entry.Length > maxExtractedBytes)
                throw new InvalidDataException($"Extração bloqueada: excede o limite total de {maxExtractedBytes / (1024 * 1024)} MiB.");

            string parentDir = Path.GetDirectoryName(fileTarget)!;
            Directory.CreateDirectory(parentDir);
            EnsureNoReparsePoints(parentDir);

            using var entryStream = entry.Open();
            using var outStream = new FileStream(fileTarget, FileMode.Create, FileAccess.Write, FileShare.None);
            byte[] buf = new byte[65536];
            int count;
            while ((count = entryStream.Read(buf, 0, buf.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                totalExtracted += count;
                if (totalExtracted > maxExtractedBytes)
                    throw new InvalidDataException($"Extração abortada: bomba ZIP ou tamanho excedido ({maxExtractedBytes / (1024 * 1024)} MiB).");
                outStream.Write(buf, 0, count);
            }
        }
    }

    public static void CopyDirectorySafely(string sourceDir, string destinationDir)
    {
        EnsureNoReparsePoints(sourceDir);
        EnsureNoReparsePoints(destinationDir);
        Directory.CreateDirectory(destinationDir);

        foreach (string dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            var info = new DirectoryInfo(dir);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Reparse point recusado durante cópia: '{info.Name}'.");
            string rel = Path.GetRelativePath(sourceDir, dir);
            string targetDir = Path.Combine(destinationDir, rel);
            EnsureNoReparsePoints(targetDir);
            Directory.CreateDirectory(targetDir);
        }

        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            EnsureNoReparsePoints(file);
            string rel = Path.GetRelativePath(sourceDir, file);
            string target = Path.Combine(destinationDir, rel);
            string targetParent = Path.GetDirectoryName(target)!;
            EnsureNoReparsePoints(targetParent);
            Directory.CreateDirectory(targetParent);
            EnsureNoReparsePoints(target);
            File.Copy(file, target, overwrite: true);
        }
    }
}
