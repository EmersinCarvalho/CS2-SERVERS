namespace CS2Servers.Core.Autonomous;

public static class InstallationPathConfig
{
    public static string GetSettingsPath(string? profileDirectory = null) =>
        Path.Combine(profileDirectory ?? AppMetadata.GetProfileDirectory(), "installation-path.txt");

    public static string GetDefaultRoot(string? profileDirectory = null) =>
        Path.Combine(profileDirectory ?? AppMetadata.GetProfileDirectory(), "Laboratory");

    public static string ReadSelectedRoot(string? profileDirectory = null)
    {
        string settingsPath = GetSettingsPath(profileDirectory);
        string defaultRoot = GetDefaultRoot(profileDirectory);
        try
        {
            if (File.Exists(settingsPath))
            {
                string saved = File.ReadAllText(settingsPath).Trim();
                return string.IsNullOrWhiteSpace(saved) ? defaultRoot : saved;
            }
        }
        catch
        {
        }

        return defaultRoot;
    }

    public static async Task SaveSelectedRootAsync(string root, string? profileDirectory = null, CancellationToken token = default)
    {
        string settingsPath = GetSettingsPath(profileDirectory);
        string? dir = Path.GetDirectoryName(settingsPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        string tmp = settingsPath + ".tmp";
        await File.WriteAllTextAsync(tmp, root.Trim(), token).ConfigureAwait(false);
        File.Move(tmp, settingsPath, overwrite: true);
    }
}
