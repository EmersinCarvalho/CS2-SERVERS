using System.Reflection;

namespace CS2Servers.Core;

public static class AppMetadata
{
    public const string ProductName = "CS2 Servers V2";
    public const string Platform = "Windows x64";
    public const string Architecture = "C# WPF · .NET 10";
#if UI_PREVIEW
    public const string RunningMutexName = @"Local\CS2ServersV2_UiPreview_AppRunning";
    private const string ProfileName = "V2UiPreview";
    public static bool IsUiPreview => true;
#else
    public const string RunningMutexName = @"Local\CS2ServersV2_AppRunning";
    private const string ProfileName = "V2";
    public static bool IsUiPreview => false;
#endif
    public const string FirstRunMarkerFileName = "first-run-completed.txt";

    public static string Version { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var attr = typeof(AppMetadata).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        string? raw = attr?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(raw))
            return "2.2.15";
        int plus = raw.IndexOf('+');
        return plus > 0 ? raw[..plus] : raw.Trim();
    }

    public static string GetDefaultProfileDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CS2Servers",
        ProfileName);

    public static string GetProfileDirectory()
    {
#if !UI_PREVIEW
        string? overrideDir = Environment.GetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir) && TryNormalizeOverridePath(overrideDir, out string? safePath))
            return safePath!;
#endif
        return GetDefaultProfileDirectory();
    }

    private static bool TryNormalizeOverridePath(string candidate, out string? normalized)
    {
        normalized = null;
        string trimmed = candidate.Trim();
        if (!Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            return false;

        try
        {
            string full = Path.GetFullPath(trimmed);
            for (var dir = new DirectoryInfo(full); dir is not null; dir = dir.Parent)
            {
                if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return false;
            }
            normalized = full;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    public static bool ShouldShowFirstRun(string profileDirectory, int activeInstanceCount, bool isBaseVerified)
    {
        if (activeInstanceCount > 0 || isBaseVerified)
            return false;
        string marker = Path.Combine(Path.GetFullPath(profileDirectory), FirstRunMarkerFileName);
        return !File.Exists(marker);
    }

    public static void MarkFirstRunCompleted(string profileDirectory)
    {
        string dir = Path.GetFullPath(profileDirectory);
        Directory.CreateDirectory(dir);
        string marker = Path.Combine(dir, FirstRunMarkerFileName);
        File.WriteAllText(marker, Version);
    }
}
