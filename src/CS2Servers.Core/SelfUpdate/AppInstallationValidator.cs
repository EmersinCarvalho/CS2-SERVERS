using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.SelfUpdate;

public sealed record AppInstallManifest(
    string Product,
    string AppId,
    string Version,
    string NumericVersion,
    IReadOnlyList<string> RequiredExecutables,
    DateTimeOffset GeneratedAtUtc);

public enum AppInstallDirStatus
{
    EmptyOrNew,
    ValidV2Installation,
    IncompleteV2Installation,
    ResidualV2FilesOnly,
    BlockedV1Path,
    BlockedUnknownFiles,
    InvalidPath
}

public sealed record AppInstallInspection(
    string TargetDirectory,
    AppInstallDirStatus Status,
    string? DetectedVersion,
    bool HasVersionMismatch,
    IReadOnlyList<string> MissingExecutables,
    IReadOnlyList<string> ResidualV2Entries,
    IReadOnlyList<string> UnknownEntries,
    string RecommendedAction,
    string Summary);

public sealed record ExecutableParityResult(
    bool IsValid,
    string? CommonVersion,
    IReadOnlyList<string> MissingExecutables,
    IReadOnlyDictionary<string, string?> VersionsByExecutable,
    string Summary);

public static class AppInstallationValidator
{
    public const string ManifestFileName = ".cs2servers-v2-install.json";
    public const string AppId = "{9E5C7A1B-4D82-4F6E-B319-7A2F5C8E4D02}";

    public static readonly string[] RequiredExecutables =
    [
        "CS2Servers.Desktop.exe",
        "CS2Servers.Worker.exe",
        "CS2Servers.Updater.exe"
    ];

    private static readonly HashSet<string> RecognizedAppEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        ManifestFileName,
        "current-version.json",
        "current-version.json.tmp",
        "CS2Servers.Desktop.exe",
        "CS2Servers.Worker.exe",
        "CS2Servers.Updater.exe",
        "D3DCompiler_47_cor3.dll",
        "PenImc_cor3.dll",
        "PresentationNative_cor3.dll",
        "vcruntime140_cor3.dll",
        "wpfgfx_cor3.dll",
        "Demo",
        ".updater",
        "logs",
        "staging",
        "unins000.exe",
        "unins000.dat",
        "unins000.msg",
        "unins001.exe",
        "unins001.dat"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static bool IsRecognizedV2AppEntry(string entryName) =>
        RecognizedAppEntries.Contains(entryName) ||
        entryName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    public static AppInstallInspection InspectDirectory(string? targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory) ||
            !Path.IsPathFullyQualified(targetDirectory.Trim()) ||
            targetDirectory.Trim().StartsWith(@"\\", StringComparison.Ordinal))
        {
            return new AppInstallInspection(
                targetDirectory ?? "",
                AppInstallDirStatus.InvalidPath,
                null,
                false,
                RequiredExecutables,
                [],
                [],
                "Escolher outra pasta",
                "Escolha um diretório local absoluto para instalar o CS2 Servers V2.");
        }

        string full = Path.GetFullPath(targetDirectory.Trim()).TrimEnd(Path.DirectorySeparatorChar);
        if (BasePathSafetyValidator.IsV1Path(full))
        {
            return new AppInstallInspection(
                full,
                AppInstallDirStatus.BlockedV1Path,
                null,
                false,
                RequiredExecutables,
                [],
                [],
                "Bloquear",
                "A pasta C:\\CS2Manager pertence à instalação V1 e nunca pode ser modificada pela V2.");
        }

        if (!Directory.Exists(full))
        {
            return new AppInstallInspection(
                full,
                AppInstallDirStatus.EmptyOrNew,
                null,
                false,
                RequiredExecutables,
                [],
                [],
                "Instalação limpa",
                "Diretório pronto para nova instalação.");
        }

        string[] entries = Directory.EnumerateFileSystemEntries(full)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Cast<string>()
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (entries.Length == 0)
        {
            return new AppInstallInspection(
                full,
                AppInstallDirStatus.EmptyOrNew,
                null,
                false,
                RequiredExecutables,
                [],
                [],
                "Instalação limpa",
                "Pasta vazia pronta para nova instalação.");
        }

        string[] unknown = entries.Where(e => !IsRecognizedV2AppEntry(e)).ToArray();
        if (unknown.Length > 0)
        {
            string[] sample = unknown.Take(10).ToArray();
            return new AppInstallInspection(
                full,
                AppInstallDirStatus.BlockedUnknownFiles,
                null,
                false,
                RequiredExecutables,
                [],
                sample,
                "Escolher outra pasta",
                $"A pasta contém ficheiros desconhecidos ({string.Join(", ", sample)}). Nenhum ficheiro foi alterado.");
        }

        var parity = VerifyExecutableSuiteParity(full);
        var manifest = TryReadManifest(full);
        bool hasConfirmedIdentity =
            (manifest is not null && string.Equals(manifest.Product, AppMetadata.ProductName, StringComparison.OrdinalIgnoreCase)) ||
            RequiredExecutables.Any(exe => IsV2ProductExecutable(Path.Combine(full, exe)));

        if (parity.MissingExecutables.Count == RequiredExecutables.Length)
        {
            return new AppInstallInspection(
                full,
                AppInstallDirStatus.ResidualV2FilesOnly,
                manifest?.Version,
                false,
                parity.MissingExecutables,
                entries,
                [],
                "Reinstalar na mesma pasta",
                "Restam apenas ficheiros reconhecidos da V2 (resíduos). É seguro reinstalar nesta pasta.");
        }

        if (!hasConfirmedIdentity)
        {
            return new AppInstallInspection(
                full,
                AppInstallDirStatus.BlockedUnknownFiles,
                null,
                false,
                parity.MissingExecutables,
                [],
                entries.Take(10).ToArray(),
                "Escolher outra pasta",
                "Os executáveis presentes não confirmam identidade CS2 Servers V2.");
        }

        bool hasMismatch = parity.VersionsByExecutable.Values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() > 1;

        if (parity.IsValid)
        {
            return new AppInstallInspection(
                full,
                AppInstallDirStatus.ValidV2Installation,
                parity.CommonVersion ?? manifest?.Version,
                false,
                [],
                [],
                [],
                "Atualizar / Reparar",
                $"Instalação válida do CS2 Servers V2 ({parity.CommonVersion ?? manifest?.Version}) detetada.");
        }

        return new AppInstallInspection(
            full,
            AppInstallDirStatus.IncompleteV2Installation,
            parity.CommonVersion ?? manifest?.Version,
            hasMismatch,
            parity.MissingExecutables,
            [],
            [],
            "Reparar instalação",
            parity.Summary);
    }

    public static ExecutableParityResult VerifyExecutableSuiteParity(string installDirectory, string? expectedVersion = null)
    {
        string full = Path.GetFullPath(installDirectory);
        var missing = new List<string>();
        var versions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (string exeName in RequiredExecutables)
        {
            string exePath = Path.Combine(full, exeName);
            if (!File.Exists(exePath) || new FileInfo(exePath).Length == 0)
            {
                missing.Add(exeName);
                versions[exeName] = null;
                continue;
            }

            try
            {
                var info = FileVersionInfo.GetVersionInfo(exePath);
                versions[exeName] = info.FileVersion?.Trim();
            }
            catch
            {
                versions[exeName] = null;
            }
        }

        if (missing.Count > 0)
        {
            return new ExecutableParityResult(
                false,
                null,
                missing,
                versions,
                $"Instalação incompleta: executável(eis) em falta ({string.Join(", ", missing)}).");
        }

        var distinct = versions.Values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (distinct.Length == 0)
        {
            return new ExecutableParityResult(false, null, [], versions, "Não foi possível confirmar a versão dos executáveis instalados.");
        }

        if (distinct.Length > 1)
        {
            string detail = string.Join(", ", versions.Select(kv => $"{kv.Key}={kv.Value ?? "?"}"));
            return new ExecutableParityResult(
                false,
                null,
                [],
                versions,
                $"Versões incompatíveis entre componentes ({detail}).");
        }

        string common = distinct[0]!;
        if (!string.IsNullOrWhiteSpace(expectedVersion))
        {
            string expPrefix = expectedVersion.Trim();
            bool matches = string.Equals(common, expPrefix, StringComparison.OrdinalIgnoreCase) ||
                           common.StartsWith(expPrefix + ".", StringComparison.OrdinalIgnoreCase);
            if (!matches)
            {
                return new ExecutableParityResult(
                    false,
                    common,
                    [],
                    versions,
                    $"Versão instalada ({common}) difere da esperada ({expPrefix}).");
            }
        }

        return new ExecutableParityResult(true, common, [], versions, $"Paridade confirmada ({common}).");
    }

    public static void CleanSafeV2Residuals(string installDirectory)
    {
        string full = Path.GetFullPath(installDirectory);
        if (!Directory.Exists(full) || BasePathSafetyValidator.IsV1Path(full))
            return;

        string stagingDir = Path.Combine(full, ".updater", "staging");
        if (Directory.Exists(stagingDir))
        {
            try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }

        foreach (string tmp in Directory.EnumerateFiles(full, "*.tmp", SearchOption.TopDirectoryOnly))
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    public static AppInstallManifest? TryReadManifest(string installDirectory)
    {
        string path = Path.Combine(Path.GetFullPath(installDirectory), ManifestFileName);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<AppInstallManifest>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static async Task WriteManifestAsync(string installDirectory, string version, string numericVersion, CancellationToken token = default)
    {
        string full = Path.GetFullPath(installDirectory);
        Directory.CreateDirectory(full);
        var manifest = new AppInstallManifest(
            AppMetadata.ProductName,
            AppId,
            version,
            numericVersion,
            RequiredExecutables,
            DateTimeOffset.UtcNow);
        string path = Path.Combine(full, ManifestFileName);
        string tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(manifest, JsonOptions), new UTF8Encoding(false), token).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }

    private static bool IsV2ProductExecutable(string exePath)
    {
        if (!File.Exists(exePath)) return false;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            return string.Equals(info.ProductName?.Trim(), AppMetadata.ProductName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
