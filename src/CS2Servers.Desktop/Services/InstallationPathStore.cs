using System.IO;
using CS2Servers.Core;

namespace CS2Servers.Desktop.Services;

/// <summary>
/// Centraliza a leitura e persistência em cache do caminho da base CS2 V2.
/// </summary>
public static class InstallationPathStore
{
    private static readonly object RootCacheSync = new();
    private static string? cachedSettingsPath;
    private static string? cachedRoot;
    private static DateTime cachedRootWriteUtc;
    private static bool hasCachedRoot;

    public static string SettingsPath => Path.Combine(AppMetadata.GetProfileDirectory(), "installation-path.txt");

    public static string DefaultRoot => Path.Combine(AppMetadata.GetProfileDirectory(), "Laboratory");

    public static void InvalidateSelectedRootCache()
    {
        lock (RootCacheSync)
        {
            hasCachedRoot = false;
            cachedSettingsPath = null;
            cachedRoot = null;
            cachedRootWriteUtc = default;
        }
    }

    public static string SelectedRoot
    {
        get
        {
            string settingsPath = SettingsPath;
            try
            {
                if (File.Exists(settingsPath))
                {
                    DateTime writeUtc = File.GetLastWriteTimeUtc(settingsPath);
                    lock (RootCacheSync)
                    {
                        if (hasCachedRoot
                            && string.Equals(cachedSettingsPath, settingsPath, StringComparison.OrdinalIgnoreCase)
                            && cachedRootWriteUtc == writeUtc
                            && !string.IsNullOrWhiteSpace(cachedRoot))
                        {
                            return cachedRoot;
                        }
                    }

                    string saved = File.ReadAllText(settingsPath).Trim();
                    lock (RootCacheSync)
                    {
                        cachedSettingsPath = settingsPath;
                        cachedRoot = string.IsNullOrWhiteSpace(saved) ? DefaultRoot : saved;
                        cachedRootWriteUtc = writeUtc;
                        hasCachedRoot = true;
                        return cachedRoot;
                    }
                }
            }
            catch
            {
                // Ignorar erro transitório de leitura; devolve raiz predefinida.
            }

            lock (RootCacheSync)
            {
                cachedSettingsPath = settingsPath;
                cachedRoot = DefaultRoot;
                cachedRootWriteUtc = default;
                hasCachedRoot = true;
                return cachedRoot;
            }
        }
    }

    public static async Task SaveSelectedRootAsync(string root, CancellationToken token = default)
    {
        string? dir = Path.GetDirectoryName(SettingsPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(SettingsPath, root, token);
        InvalidateSelectedRootCache();
    }
}
