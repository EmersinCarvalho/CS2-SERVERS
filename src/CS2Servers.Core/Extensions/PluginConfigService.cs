using System.Text;
using System.Text.Json;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Extensions;

public sealed class PluginConfigService
{
    public IReadOnlyList<PluginConfigFileInfo> DiscoverConfigs(
        Installation? installation,
        string? pluginNameFilter = null,
        PluginScopeKind? scopeFilter = null,
        string? instanceIdFilter = null)
    {
        if (installation is null) return [];
        var files = new List<PluginConfigFileInfo>();

        bool includeShared = scopeFilter is null or PluginScopeKind.Global or PluginScopeKind.LegacyShared;
        bool includePerInstance = scopeFilter is null or PluginScopeKind.PerInstance;

        if (includeShared)
        {
            string addonsRoot = Path.Combine(installation.BaseDirectory, "game", "csgo", "addons");
            if (Directory.Exists(addonsRoot))
            {
                var roots = new List<string>
                {
                    Path.Combine(addonsRoot, "metamod"),
                    Path.Combine(addonsRoot, "counterstrikesharp", "configs"),
                    Path.Combine(addonsRoot, "cs2fixes", "cfg"),
                    Path.Combine(addonsRoot, "cs2fixes", "configs")
                };

                foreach (string dir in roots.Where(Directory.Exists))
                {
                    foreach (string path in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
                    {
                        if (DirectoryJunctionHelper.IsReparsePoint(path)) continue;
                        if (TryGetFormat(path, out var format))
                        {
                            string rel = Path.GetRelativePath(addonsRoot, path);
                            if (!string.IsNullOrWhiteSpace(pluginNameFilter) &&
                                !rel.Contains(pluginNameFilter, StringComparison.OrdinalIgnoreCase))
                                continue;

                            var fileScope = scopeFilter == PluginScopeKind.LegacyShared
                                ? PluginScopeKind.LegacyShared
                                : PluginScopeKind.Global;
                            string labelPrefix = scopeFilter == PluginScopeKind.LegacyShared ? "[Legado] " : "[Global] ";
                            files.Add(new PluginConfigFileInfo(path, labelPrefix + rel, format, File.Exists(path + ".bak"), fileScope, null));
                        }
                    }
                }
            }
        }

        if (includePerInstance)
        {
            string instancesDir = Path.Combine(installation.Root, "instances");
            if (Directory.Exists(instancesDir))
            {
                foreach (string instDir in Directory.EnumerateDirectories(instancesDir))
                {
                    string instId = Path.GetFileName(instDir);
                    if (!string.IsNullOrWhiteSpace(instanceIdFilter) &&
                        !string.Equals(instId, instanceIdFilter, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string cfgRoot = Path.Combine(instDir, "plugins-store", "configs");
                    if (!Directory.Exists(cfgRoot)) continue;

                    foreach (string path in Directory.EnumerateFiles(cfgRoot, "*.*", SearchOption.AllDirectories))
                    {
                        if (DirectoryJunctionHelper.IsReparsePoint(path)) continue;
                        if (TryGetFormat(path, out var format))
                        {
                            string rel = Path.GetRelativePath(cfgRoot, path);
                            if (!string.IsNullOrWhiteSpace(pluginNameFilter) &&
                                !rel.Contains(pluginNameFilter, StringComparison.OrdinalIgnoreCase))
                                continue;

                            files.Add(new PluginConfigFileInfo(path, $"[{instId}] {rel}", format, File.Exists(path + ".bak"), PluginScopeKind.PerInstance, instId));
                        }
                    }
                }
            }
        }

        return files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool TryGetFormat(string filePath, out PluginConfigFormat format)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        format = ext switch
        {
            ".json" => PluginConfigFormat.Json,
            ".cfg" => PluginConfigFormat.Cfg,
            ".ini" => PluginConfigFormat.Ini,
            ".toml" => PluginConfigFormat.Toml,
            _ => default
        };
        return ext is ".json" or ".cfg" or ".ini" or ".toml";
    }

    public static string? ValidateSyntax(PluginConfigFormat format, string content)
    {
        if (content.Contains('\0'))
            return "O ficheiro contém caracteres NUL inválidos.";

        switch (format)
        {
            case PluginConfigFormat.Json:
                try
                {
                    using var _ = JsonDocument.Parse(content, new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
                    return null;
                }
                catch (JsonException ex)
                {
                    return $"JSON inválido na linha {ex.LineNumber + 1}: {ex.Message}";
                }

            case PluginConfigFormat.Cfg:
                return ValidateQuotesPerLine(content, "//");

            case PluginConfigFormat.Ini:
                return ValidateIni(content);

            case PluginConfigFormat.Toml:
                return ValidateToml(content);

            default:
                return null;
        }
    }

    public async Task<string> ReadAsync(Installation installation, string filePath, CancellationToken token = default)
    {
        EnsureInsideAddonsConfigs(installation, filePath);
        ArchiveSecurity.EnsureNoReparsePoints(filePath);
        return await File.ReadAllTextAsync(filePath, token);
    }

    public async Task SaveWithBackupAsync(
        Installation installation,
        string filePath,
        string content,
        CancellationToken token = default)
    {
        EnsureInsideAddonsConfigs(installation, filePath);
        ArchiveSecurity.EnsureNoReparsePoints(filePath);
        if (!TryGetFormat(filePath, out var format))
            throw new InvalidDataException("Formato de configuração não suportado (use JSON, CFG, INI ou TOML).");

        string? syntaxError = ValidateSyntax(format, content);
        if (syntaxError is not null)
            throw new InvalidDataException(syntaxError);

        string backupPath = filePath + ".bak";
        if (File.Exists(filePath))
            File.Copy(filePath, backupPath, overwrite: true);

        string tmp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, content, new UTF8Encoding(false), token);
            File.Move(tmp, filePath, true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public async Task<string> RestoreBackupAsync(Installation installation, string filePath, CancellationToken token = default)
    {
        EnsureInsideAddonsConfigs(installation, filePath);
        ArchiveSecurity.EnsureNoReparsePoints(filePath);
        string backupPath = filePath + ".bak";
        if (!File.Exists(backupPath))
            throw new FileNotFoundException("Não existe backup anterior (.bak) para este ficheiro.");

        string content = await File.ReadAllTextAsync(backupPath, token);
        if (TryGetFormat(filePath, out var format))
        {
            string? syntaxError = ValidateSyntax(format, content);
            if (syntaxError is not null)
                throw new InvalidDataException("O backup tem sintaxe inválida e não foi reposto: " + syntaxError);
        }

        string tmp = filePath + ".restore.tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, content, new UTF8Encoding(false), token);
            File.Move(tmp, filePath, true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
        return content;
    }

    private static void EnsureInsideAddonsConfigs(Installation installation, string filePath)
    {
        string target = Path.GetFullPath(filePath);
        string addonsRoot = Path.GetFullPath(Path.Combine(installation.BaseDirectory, "game", "csgo", "addons")) + Path.DirectorySeparatorChar;
        if (target.StartsWith(addonsRoot, StringComparison.OrdinalIgnoreCase))
            return;

        string instancesRoot = Path.GetFullPath(Path.Combine(installation.Root, "instances")) + Path.DirectorySeparatorChar;
        if (target.StartsWith(instancesRoot, StringComparison.OrdinalIgnoreCase))
        {
            string rel = target[instancesRoot.Length..];
            string[] parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Length >= 4 &&
                string.Equals(parts[1], "plugins-store", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(parts[2], "configs", StringComparison.OrdinalIgnoreCase))
                return;
        }

        throw new UnauthorizedAccessException("Caminho de configuração fora das áreas permitidas de plugins da base V2.");
    }

    private static string? ValidateQuotesPerLine(string content, string commentPrefix)
    {
        string[] lines = content.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith(commentPrefix, StringComparison.Ordinal)) continue;
            bool inQuotes = false;
            for (int c = 0; c < line.Length; c++)
            {
                if (line[c] == '"' && (c == 0 || line[c - 1] != '\\'))
                    inQuotes = !inQuotes;
            }
            if (inQuotes) return $"Aspas por fechar na linha {i + 1}.";
        }
        return null;
    }

    private static string? ValidateIni(string content)
    {
        string[] lines = content.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
            if (line.StartsWith('['))
            {
                if (!line.EndsWith(']') || line.Length < 3)
                    return $"Secção INI inválida na linha {i + 1}.";
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0)
                return $"Esperado 'chave = valor' na linha {i + 1}.";
        }
        return null;
    }

    private static string? ValidateToml(string content)
    {
        string[] lines = content.Replace("\r\n", "\n").Split('\n');
        bool inMultilineArray = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            if (inMultilineArray)
            {
                if (line.Contains(']')) inMultilineArray = false;
                continue;
            }

            if (line.StartsWith('['))
            {
                if (!line.EndsWith(']') || line.Length < 3)
                    return $"Cabeçalho TOML inválido na linha {i + 1}.";
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq <= 0)
                return $"Esperado 'chave = valor' na linha {i + 1}.";

            string val = line[(eq + 1)..].Trim();
            if (val.StartsWith('[') && !val.Contains(']'))
                inMultilineArray = true;

            bool inDouble = false;
            for (int c = 0; c < line.Length; c++)
            {
                if (line[c] == '"' && (c == 0 || line[c - 1] != '\\'))
                    inDouble = !inDouble;
            }
            if (inDouble) return $"Aspas TOML por fechar na linha {i + 1}.";
        }
        return null;
    }
}
