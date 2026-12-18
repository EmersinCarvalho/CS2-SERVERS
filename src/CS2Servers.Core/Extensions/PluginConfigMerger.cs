using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CS2Servers.Core.Extensions;

public sealed record ConfigMergeResult(
    int AddedFilesCount,
    int MergedJsonFilesCount,
    int PreservedFilesCount,
    IReadOnlyList<string> Conflicts);

public static class PluginConfigMerger
{
    private static readonly JsonSerializerOptions WriteIndentedOptions = new()
    {
        WriteIndented = true
    };

    public static ConfigMergeResult MergeDirectoryPreservingCustomConfigs(string sourceConfigDir, string destConfigDir)
    {
        ArchiveSecurity.EnsureNoReparsePoints(sourceConfigDir);
        ArchiveSecurity.EnsureNoReparsePoints(destConfigDir);
        Directory.CreateDirectory(destConfigDir);

        int added = 0;
        int mergedJson = 0;
        int preserved = 0;
        var conflicts = new List<string>();

        foreach (string dir in Directory.EnumerateDirectories(sourceConfigDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceConfigDir, dir);
            Directory.CreateDirectory(Path.Combine(destConfigDir, rel));
        }

        foreach (string srcFile in Directory.EnumerateFiles(sourceConfigDir, "*", SearchOption.AllDirectories))
        {
            ArchiveSecurity.EnsureNoReparsePoints(srcFile);
            string rel = Path.GetRelativePath(sourceConfigDir, srcFile);
            string destFile = Path.Combine(destConfigDir, rel);
            string destParent = Path.GetDirectoryName(destFile)!;
            ArchiveSecurity.EnsureNoReparsePoints(destParent);
            Directory.CreateDirectory(destParent);

            if (!File.Exists(destFile))
            {
                File.Copy(srcFile, destFile, overwrite: false);
                added++;
                continue;
            }

            if (Path.GetExtension(destFile).Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                var (changed, conflict) = TryMergeJsonFile(srcFile, destFile);
                if (conflict is not null)
                {
                    conflicts.Add($"{rel}: {conflict}");
                    preserved++;
                }
                else if (changed)
                {
                    mergedJson++;
                }
                else
                {
                    preserved++;
                }
            }
            else
            {
                // Preserve custom CFG/INI/TOML/YAML values without overwriting
                preserved++;
            }
        }

        return new ConfigMergeResult(added, mergedJson, preserved, conflicts);
    }

    public static void VerifyPluginSnapshot(string sourcePluginDir, string snapshotDir, string pluginName)
    {
        if (!Directory.Exists(snapshotDir))
            throw new IOException($"Snapshot de segurança ausente em '{snapshotDir}'.");

        ArchiveSecurity.EnsureNoReparsePoints(snapshotDir);
        string dllPath = Path.Combine(snapshotDir, pluginName + ".dll");
        if (!File.Exists(dllPath) || new FileInfo(dllPath).Length == 0)
        {
            bool anyDll = Directory.EnumerateFiles(snapshotDir, "*.dll", SearchOption.TopDirectoryOnly)
                .Any(f => new FileInfo(f).Length > 0);
            if (!anyDll)
                throw new IOException($"Snapshot inválido: nenhuma DLL válida encontrada em '{snapshotDir}'.");
        }

        if (Directory.Exists(sourcePluginDir))
        {
            int srcCount = Directory.EnumerateFiles(sourcePluginDir, "*", SearchOption.AllDirectories).Count();
            int snapCount = Directory.EnumerateFiles(snapshotDir, "*", SearchOption.AllDirectories).Count();
            if (snapCount < srcCount)
                throw new IOException($"Snapshot incompleto para '{pluginName}' ({snapCount}/{srcCount} ficheiros).");
        }
    }

    private static (bool Changed, string? Conflict) TryMergeJsonFile(string defaultSourcePath, string userDestPath)
    {
        try
        {
            var srcNode = JsonNode.Parse(File.ReadAllText(defaultSourcePath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var dstNode = JsonNode.Parse(File.ReadAllText(userDestPath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

            if (srcNode is not JsonObject srcObj || dstNode is not JsonObject dstObj)
                return (false, "estrutura JSON não-objeto mantida como está para evitar perda de dados.");

            bool changed = false;
            string? conflict = MergeJsonObject(srcObj, dstObj, ref changed);
            if (changed)
            {
                string tmp = userDestPath + ".merge.tmp";
                File.WriteAllText(tmp, dstObj.ToJsonString(WriteIndentedOptions), new UTF8Encoding(false));
                File.Move(tmp, userDestPath, overwrite: true);
            }
            return (changed, conflict);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return (false, $"JSON personalizado mantido sem alteração ({ex.Message}).");
        }
    }

    private static string? MergeJsonObject(JsonObject sourceDefaults, JsonObject targetUser, ref bool changed)
    {
        string? conflict = null;
        foreach (var kv in sourceDefaults)
        {
            if (!targetUser.ContainsKey(kv.Key))
            {
                targetUser[kv.Key] = kv.Value?.DeepClone();
                changed = true;
                continue;
            }

            if (kv.Value is JsonObject srcChild)
            {
                if (targetUser[kv.Key] is JsonObject dstChild)
                {
                    string? nested = MergeJsonObject(srcChild, dstChild, ref changed);
                    conflict ??= nested;
                }
                else
                {
                    // Incompatible type vs user scalar/array -> preserve user value and note conflict
                    conflict ??= $"chave '{kv.Key}' tem tipo personalizado incompatível com novo bloco padrão; valor atual preservado";
                }
            }
        }
        return conflict;
    }
}
