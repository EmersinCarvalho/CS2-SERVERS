using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CS2Servers.Core.Extensions;

public sealed record ValidatedPluginPayload(
    string PluginName,
    string PluginSourceDirectory,
    string? ConfigSourceDirectory,
    string? GameDataSourceDirectory,
    string? SharedSourceDirectory,
    string? ManifestVersion,
    string? InternalDllVersion,
    string Author,
    string Description,
    IReadOnlyList<string> Dependencies,
    string? RequiredCssApiVersion);

public static partial class PluginPackageValidator
{
    [GeneratedRegex(@"^[a-zA-Z0-9_.-]{1,100}$")]
    private static partial Regex SafePluginNameRegex();

    private static readonly HashSet<string> BlockedExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1",
        ".vbs", ".vbe", ".wsf", ".wsh", ".hta",
        ".exe", ".msi", ".msix", ".scr", ".com", ".pif", ".reg"
    };

    private static readonly HashSet<string> SourceCodeIndicators = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".sln", ".cs", ".ts", ".tsx", ".jsx", ".prisma"
    };

    public static ValidatedPluginPayload ValidateAndLocatePayload(string stagingDirectory, CancellationToken token = default)
    {
        ArchiveSecurity.EnsureNoReparsePoints(stagingDirectory);

        bool sawSourceOrWebFiles = false;
        string? firstSourceIndicator = null;

        foreach (string file in Directory.EnumerateFiles(stagingDirectory, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            string ext = Path.GetExtension(file);
            string fileName = Path.GetFileName(file);

            if (BlockedExecutableExtensions.Contains(ext))
            {
                throw new InvalidDataException(
                    $"Pacote recusado por segurança: contém ficheiro executável ou script '{fileName}' ({ext}), proibido em plugins.");
            }

            if (SourceCodeIndicators.Contains(ext) ||
                fileName.Equals("package.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("tsconfig.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase))
            {
                sawSourceOrWebFiles = true;
                firstSourceIndicator ??= fileName;
            }
        }

        var located = TryLocateCssPayload(stagingDirectory);
        if (located is null)
        {
            if (sawSourceOrWebFiles)
            {
                throw new InvalidDataException(
                    $"O pacote contém código-fonte ou projeto não compilado ('{firstSourceIndicator}'), e não um plugin CounterStrikeSharp compilado. " +
                    "O gestor não compila código-fonte automaticamente; selecione uma release com o pacote .zip compilado.");
            }

            throw new InvalidDataException(
                "Estrutura de plugin CounterStrikeSharp inválida: nenhum '<Nome>/<Nome>.dll' compilado foi encontrado no pacote.");
        }

        var (pluginName, pluginDir, configDir, gameDataDir, sharedDir) = located.Value;
        var (manifestVer, dllVer, author, desc, deps, requiredCssApi) = ReadManifestDepsAndDll(pluginDir, pluginName);

        return new ValidatedPluginPayload(
            pluginName,
            pluginDir,
            configDir,
            gameDataDir,
            sharedDir,
            manifestVer,
            dllVer,
            author,
            desc,
            deps,
            requiredCssApi);
    }

    private static (string Name, string PluginDir, string? ConfigDir, string? GameDataDir, string? SharedDir)? TryLocateCssPayload(string staging)
    {
        // Case A: game/csgo/addons/counterstrikesharp/plugins/<Name>/<Name>.dll OR addons/counterstrikesharp/plugins/<Name>/<Name>.dll
        string? cssRoot = null;
        string gameCssRoot = Path.Combine(staging, "game", "csgo", "addons", "counterstrikesharp");
        string addonsCssRoot = Path.Combine(staging, "addons", "counterstrikesharp");
        string directCssRoot = Path.Combine(staging, "counterstrikesharp");

        if (Directory.Exists(Path.Combine(gameCssRoot, "plugins"))) cssRoot = gameCssRoot;
        else if (Directory.Exists(Path.Combine(addonsCssRoot, "plugins"))) cssRoot = addonsCssRoot;
        else if (Directory.Exists(Path.Combine(directCssRoot, "plugins"))) cssRoot = directCssRoot;

        if (cssRoot is not null)
        {
            string cssPlugins = Path.Combine(cssRoot, "plugins");
            foreach (string dir in Directory.EnumerateDirectories(cssPlugins))
            {
                string name = Path.GetFileName(dir);
                if (name.Equals("disabled", StringComparison.OrdinalIgnoreCase)) continue;
                if (SafePluginNameRegex().IsMatch(name) && File.Exists(Path.Combine(dir, name + ".dll")))
                {
                    string cfg = Path.Combine(cssRoot, "configs", "plugins", name);
                    string gd = Path.Combine(cssRoot, "gamedata");
                    string sh = Path.Combine(cssRoot, "shared");
                    return (
                        name,
                        dir,
                        Directory.Exists(cfg) ? cfg : null,
                        Directory.Exists(gd) ? gd : null,
                        Directory.Exists(sh) ? sh : null);
                }
            }
        }

        // Case B: plugins/<Name>/<Name>.dll at staging root
        string rootPlugins = Path.Combine(staging, "plugins");
        if (Directory.Exists(rootPlugins))
        {
            foreach (string dir in Directory.EnumerateDirectories(rootPlugins))
            {
                string name = Path.GetFileName(dir);
                if (name.Equals("disabled", StringComparison.OrdinalIgnoreCase)) continue;
                if (SafePluginNameRegex().IsMatch(name) && File.Exists(Path.Combine(dir, name + ".dll")))
                {
                    string cfg = Path.Combine(staging, "configs", "plugins", name);
                    string gd = Path.Combine(staging, "gamedata");
                    string sh = Path.Combine(staging, "shared");
                    return (
                        name,
                        dir,
                        Directory.Exists(cfg) ? cfg : null,
                        Directory.Exists(gd) ? gd : null,
                        Directory.Exists(sh) ? sh : null);
                }
            }
        }

        // Case C: <Name>/<Name>.dll directly at staging root (e.g. RockTheVote/RockTheVote.dll)
        foreach (string dir in Directory.EnumerateDirectories(staging))
        {
            string name = Path.GetFileName(dir);
            if (name.Equals("configs", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("gamedata", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("shared", StringComparison.OrdinalIgnoreCase))
                continue;

            if (SafePluginNameRegex().IsMatch(name) && File.Exists(Path.Combine(dir, name + ".dll")))
            {
                string cfg = Path.Combine(staging, "configs", "plugins", name);
                string gd = Path.Combine(staging, "gamedata");
                string sh = Path.Combine(staging, "shared");
                return (
                    name,
                    dir,
                    Directory.Exists(cfg) ? cfg : null,
                    Directory.Exists(gd) ? gd : null,
                    Directory.Exists(sh) ? sh : null);
            }
        }

        // Case D: Single DLL at staging root (e.g. simple test archives)
        var rootDlls = Directory.EnumerateFiles(staging, "*.dll", SearchOption.TopDirectoryOnly).ToArray();
        if (rootDlls.Length == 1)
        {
            string name = Path.GetFileNameWithoutExtension(rootDlls[0]);
            if (SafePluginNameRegex().IsMatch(name))
                return (name, staging, null, null, null);
        }

        return null;
    }

    public static (string? ManifestVersion, string? InternalDllVersion, string Author, string Description, IReadOnlyList<string> Dependencies, string? RequiredCssApiVersion)
        ReadManifestDepsAndDll(string pluginDir, string pluginName)
    {
        string? manifestVersion = null;
        string? dllVersion = null;
        string author = "Desconhecido";
        string desc = "Sem descrição.";
        var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CounterStrikeSharp",
            "Metamod:Source"
        };
        string? requiredCssApi = null;

        string manifestPath = Path.Combine(pluginDir, "plugin.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var r = doc.RootElement;
                if (TryGetStringCaseInsensitive(r, "version", out var v)) manifestVersion = v;
                if (TryGetStringCaseInsensitive(r, "author", out var a)) author = a;
                if (TryGetStringCaseInsensitive(r, "description", out var d)) desc = d;
            }
            catch { }
        }

        string depsPath = Path.Combine(pluginDir, pluginName + ".deps.json");
        if (File.Exists(depsPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(depsPath));
                if (doc.RootElement.TryGetProperty("libraries", out var libs) && libs.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in libs.EnumerateObject())
                    {
                        if (prop.Name.StartsWith("CounterStrikeSharp.API/", StringComparison.OrdinalIgnoreCase))
                        {
                            requiredCssApi = prop.Name["CounterStrikeSharp.API/".Length..];
                            deps.Add($"CounterStrikeSharp.API ({requiredCssApi})");
                        }
                    }
                }
            }
            catch { }
        }

        string dll = Path.Combine(pluginDir, pluginName + ".dll");
        if (File.Exists(dll))
        {
            try
            {
                var fvi = FileVersionInfo.GetVersionInfo(dll);
                if (!string.IsNullOrWhiteSpace(fvi.ProductVersion))
                    dllVersion = fvi.ProductVersion.Trim();
                else if (!string.IsNullOrWhiteSpace(fvi.FileVersion))
                    dllVersion = fvi.FileVersion.Trim();

                if (author == "Desconhecido" && !string.IsNullOrWhiteSpace(fvi.CompanyName) &&
                    !string.Equals(fvi.CompanyName.Trim(), pluginName, StringComparison.OrdinalIgnoreCase))
                {
                    author = fvi.CompanyName.Trim();
                }

                if (desc == "Sem descrição." && !string.IsNullOrWhiteSpace(fvi.FileDescription) &&
                    !string.Equals(fvi.FileDescription.Trim(), pluginName, StringComparison.OrdinalIgnoreCase))
                {
                    desc = fvi.FileDescription.Trim();
                }
            }
            catch { }
        }

        return (manifestVersion, dllVersion, author, desc, deps.ToArray(), requiredCssApi);
    }

    private static bool TryGetStringCaseInsensitive(JsonElement obj, string propertyName, out string value)
    {
        value = "";
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
            {
                string? s = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    value = s.Trim();
                    return true;
                }
            }
        }
        return false;
    }
}
