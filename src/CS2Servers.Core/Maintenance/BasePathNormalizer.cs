using System.ComponentModel;

namespace CS2Servers.Core.Maintenance;

public static class BasePathNormalizer
{
    public static bool TryNormalize(string? rawPath, out NormalizedBasePath? normalized, out string? error)
    {
        normalized = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "O caminho da base CS2 está vazio ou inválido.";
            return false;
        }

        string trimmed = rawPath.Trim().Trim('"');
        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            error = "O caminho contém caracteres inválidos.";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            error = $"Caminho inválido: {ex.Message}";
            return false;
        }

        string normalizedSeps = full.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        string root = Path.GetPathRoot(normalizedSeps) ?? "";
        if (string.IsNullOrWhiteSpace(root))
        {
            error = "Não foi possível determinar a unidade ou raiz do caminho.";
            return false;
        }

        // Strip trailing slash except drive root (e.g., C:\)
        if (normalizedSeps.Length > root.Length)
            normalizedSeps = normalizedSeps.TrimEnd(Path.DirectorySeparatorChar);

        // Walk existing segments and resolve junctions / symlinks / reparse points physically
        string resolvedPhysical = ResolveExistingReparseSegments(normalizedSeps, out bool hadReparse, out string? reparseErr);
        if (reparseErr is not null)
        {
            error = reparseErr;
            return false;
        }

        string resolvedRoot = Path.GetPathRoot(resolvedPhysical) ?? root;
        if (resolvedPhysical.Length > resolvedRoot.Length)
            resolvedPhysical = resolvedPhysical.TrimEnd(Path.DirectorySeparatorChar);

        string canonicalKey = OperatingSystem.IsWindows()
            ? resolvedPhysical.ToUpperInvariant()
            : resolvedPhysical;

        normalized = new NormalizedBasePath(canonicalKey, resolvedPhysical, hadReparse);
        return true;
    }

    private static string ResolveExistingReparseSegments(string fullPath, out bool hadReparse, out string? error)
    {
        hadReparse = false;
        error = null;

        try
        {
            string root = Path.GetPathRoot(fullPath) ?? "";
            string rel = fullPath[root.Length..];
            string[] parts = rel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            string current = root;

            for (int i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                if (!Directory.Exists(current))
                {
                    if (File.Exists(current))
                    {
                        error = $"O caminho '{current}' aponta para um ficheiro em vez de um diretório.";
                        return fullPath;
                    }
                    // Remaining segments do not exist yet; keep suffix cleanly onto resolved prefix
                    for (int j = i + 1; j < parts.Length; j++)
                        current = Path.Combine(current, parts[j]);
                    return Path.GetFullPath(current);
                }

                var dirInfo = new DirectoryInfo(current);
                if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    hadReparse = true;
                    FileSystemInfo? finalTarget = dirInfo.ResolveLinkTarget(returnFinalTarget: true);
                    if (finalTarget is null || !finalTarget.Exists)
                    {
                        error = $"Ligação simbólica ou junction inválida ou partida em '{current}'.";
                        return fullPath;
                    }
                    current = Path.GetFullPath(finalTarget.FullName);
                }
            }

            return Path.GetFullPath(current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            error = $"Falha ao resolver caminho físico da base CS2: {ex.Message}";
            return fullPath;
        }
    }

    private sealed class SecurityException : Exception { }
}
