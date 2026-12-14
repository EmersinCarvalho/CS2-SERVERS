using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CS2Servers.Core.Catalog;

public sealed record ProfileSnapshot(JsonObject Document, string Revision);

public sealed class ProfileStore(string directory)
{
    public string CatalogPath { get; } = Path.Combine(Path.GetFullPath(directory), "instances.json");
    public string BackupPath => CatalogPath + ".bak";
    public async Task<ProfileSnapshot> ReadAsync()
    {
        await MigrateAsync();
        if (!File.Exists(CatalogPath))
        {
            if (File.Exists(BackupPath)) throw new IOException("Catálogo ausente. Recupere a cópia anterior.");
            return new(new JsonObject { ["schemaVersion"] = 1, ["instances"] = new JsonArray() }, "");
        }
        return await ReadFileAsync(CatalogPath);
    }
    private static async Task<ProfileSnapshot> ReadFileAsync(string path)
    {
        byte[] bytes = await File.ReadAllBytesAsync(path);
        var document = JsonNode.Parse(ProfileProtection.Decode(bytes)) as JsonObject ?? throw new InvalidDataException("Perfil inválido.");
        Validate(document);
        return new(document, Convert.ToHexString(SHA256.HashData(bytes)));
    }
    public static JsonArray Entries(ProfileSnapshot snapshot) => (JsonArray)snapshot.Document["instances"]!;
    public static JsonObject NewInstance() => new()
    {
        ["id"] = "server-" + Guid.NewGuid().ToString("N")[..12], ["name"] = "Meu Servidor CS2",
        ["config"] = new JsonObject
        {
            ["hostname"] = "Meu Servidor CS2", ["map"] = "de_mirage", ["gameMode"] = "casual",
            ["port"] = 27015, ["maxPlayers"] = 12, ["tickrate"] = 64,
            ["password"] = "", ["startAutomatically"] = false,
            ["customOptions"] = "invsim_ws_enabled true\ninvsim_ws_immediately true",
            ["workshopAddonIds"] = new JsonArray(), ["workshopForceDownload"] = false
        }
    };
    public static CatalogInstance ToInstance(JsonObject entry, int index = 0)
    {
        using var doc = JsonDocument.Parse(entry.ToJsonString());
        var errors = new List<CatalogDiagnostic>();
        return CatalogEntryParser.Parse(doc.RootElement, index, errors)
            ?? throw new InvalidDataException(string.Join("\n", errors.Select(e => $"[{index}] {e.Field} — {e.Message}")));
    }
    public static JsonObject Normalize(JsonObject source, int index)
    {
        var data = ToInstance(source, index);
        var copy = (JsonObject)source.DeepClone();
        copy["id"] = data.Id;
        copy["name"] = data.Name;
        if (copy["config"] is not JsonObject) copy["config"] = new JsonObject();
        var config = (JsonObject)copy["config"]!;
        var defaults = (JsonObject)NewInstance()["config"]!;
        foreach (var field in defaults)
            if (!config.ContainsKey(field.Key)) config[field.Key] = field.Value?.DeepClone();
        config["hostname"] = data.Hostname;
        config["map"] = data.Map;
        config["gameMode"] = data.GameMode;
        config["port"] = data.Port;
        config["maxPlayers"] = data.MaxPlayers;
        config["tickrate"] = data.Tickrate;
        config["workshopAddonIds"] = new JsonArray(data.WorkshopAddonIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        return copy;
    }
    public static void Validate(JsonObject document)
    {
        if (document["schemaVersion"]?.ToJsonString() != "1" || document["instances"] is not JsonArray entries)
            throw new InvalidDataException("Versão ou formato do perfil inválido.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ports = new HashSet<int>();
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i] as JsonObject ?? throw new InvalidDataException($"Entrada [{i}] inválida.");
            var data = ToInstance(entry, i);
            if (!ids.Add(data.Id)) throw new InvalidDataException($"ID repetido na entrada [{i}].");
            if (entry["archived"] is not null && entry["archived"]!.ToJsonString() is not ("true" or "false"))
                throw new InvalidDataException("Indicador de arquivo inválido.");
            if (entry["archived"]?.GetValue<bool>() != true && !ports.Add(data.Port))
                throw new InvalidDataException($"Porta {data.Port} já usada por outra instância ativa.");
        }
    }
    public async Task<ProfileSnapshot> SaveAsync(ProfileSnapshot expected, JsonObject document)
    {
        Validate(document);
        Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
        await using var gate = new FileStream(CatalogPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string actual = File.Exists(CatalogPath) ? Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(CatalogPath))) : "";
        if (actual != expected.Revision) throw new IOException("O perfil foi alterado noutra janela. Abra o perfil novamente.");
        byte[] bytes = ProfileProtection.Encode(Encoding.UTF8.GetBytes(document.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        string temporary = CatalogPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes);
                stream.Flush(true);
            }
            if (File.Exists(CatalogPath)) File.Replace(temporary, CatalogPath, BackupPath);
            else File.Move(temporary, CatalogPath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return new((JsonObject)document.DeepClone(), Convert.ToHexString(SHA256.HashData(bytes)));
    }
    public async Task<ProfileSnapshot> RecoverAsync()
    {
        await MigrateAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
        await using var gate = new FileStream(CatalogPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var backup = await ReadFileAsync(BackupPath);
        if (File.Exists(CatalogPath)) File.Copy(CatalogPath, CatalogPath + ".rejected-" + Guid.NewGuid().ToString("N"));
        string temporary = CatalogPath + ".recovery.tmp";
        await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await stream.WriteAsync(ProfileProtection.Encode(Encoding.UTF8.GetBytes(backup.Document.ToJsonString())));
            stream.Flush(true);
        }
        File.Move(temporary, CatalogPath, true);
        return await ReadFileAsync(CatalogPath);
    }
    public static async Task<JsonArray> ImportAsync(string path)
    {
        var array = JsonNode.Parse(await File.ReadAllTextAsync(path)) as JsonArray ?? throw new InvalidDataException("Esperada uma lista V1.");
        var result = new JsonArray();
        for (int i = 0; i < array.Count; i++)
            result.Add(Normalize(array[i] as JsonObject ?? throw new InvalidDataException($"Entrada [{i}] inválida."), i));
        return result;
    }

    private async Task MigrateAsync()
    {
        string directory = Path.GetDirectoryName(CatalogPath)!;
        if (!Directory.Exists(directory)) return;
        await using var gate = new FileStream(CatalogPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        foreach (string path in Directory.EnumerateFiles(directory, "instances.json*"))
        {
            if (path.EndsWith(".lock") || path.EndsWith(".protecting")) continue;
            byte[] bytes = await File.ReadAllBytesAsync(path);
            if (ProfileProtection.IsProtected(bytes)) continue;
            string temporary = path + ".protecting";
            await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(ProfileProtection.Encode(bytes));
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
    }
}
