using System.IO;
using System.Text.Json;
using CS2Servers.Core;

namespace CS2Servers.Desktop.Navigation;

public sealed class UiPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string filePath;

    public UiPreferencesStore(string? path = null)
    {
        filePath = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(AppMetadata.GetProfileDirectory(), "ui-preferences.json")
            : path;
    }

    public string FilePath => filePath;

    public UiPreferences Load()
    {
        try
        {
            if (!File.Exists(filePath))
                return UiPreferences.Default;

            string json = File.ReadAllText(filePath);
            if (string.IsNullOrWhiteSpace(json))
                return UiPreferences.Default;

            var loaded = JsonSerializer.Deserialize<UiPreferences>(json, JsonOptions);
            if (loaded is null)
                return UiPreferences.Default;

            var loadedSection = Enum.IsDefined(loaded.ActiveSection) ? loaded.ActiveSection : NavSection.Dashboard;
            if (loadedSection == NavSection.ServerDetail)
                loadedSection = NavSection.Servers;

            return loaded with
            {
                ActiveSection = loadedSection,
                DashboardViewMode = Enum.IsDefined(loaded.DashboardViewMode) ? loaded.DashboardViewMode : DashboardViewMode.Grid,
                DashboardStatusFilter = Enum.IsDefined(loaded.DashboardStatusFilter) ? loaded.DashboardStatusFilter : DashboardStatusFilter.All,
                DashboardSortMode = Enum.IsDefined(loaded.DashboardSortMode) ? loaded.DashboardSortMode : DashboardSortMode.Name
            };
        }
        catch
        {
            return UiPreferences.Default;
        }
    }

    public void Save(UiPreferences preferences)
    {
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(preferences, JsonOptions);
            string tempPath = filePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            // Persistência de preferências visuais é best-effort e nunca deve impedir fechar a aplicação.
        }
    }
}
