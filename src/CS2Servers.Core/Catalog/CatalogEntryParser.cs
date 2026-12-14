using System.Text.Json;

namespace CS2Servers.Core.Catalog;

internal static class CatalogEntryParser
{
    public static CatalogInstance? Parse(JsonElement entry, int index, List<CatalogDiagnostic> diagnostics)
    {
        int initialCount = diagnostics.Count;
        void Reject(string field, string reason) => diagnostics.Add(new(index, field, reason));

        if (entry.ValueKind != JsonValueKind.Object)
        {
            Reject("$", "Esperado um objeto de instância.");
            return null;
        }

        entry.TryGetProperty("config", out var config);
        if (config.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null))
        {
            Reject("config", "Esperado um objeto de configuração.");
            return null;
        }

        JsonElement Option(string key) =>
            config.ValueKind == JsonValueKind.Object && config.TryGetProperty(key, out var value)
                ? value : default;

        entry.TryGetProperty("id", out var idField);
        string id = Text(idField)?.Trim() ?? "";
        if (id.Length == 0 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            Reject("id", "O ID tem de conter apenas letras ASCII, algarismos, hífen ou sublinhado.");

        entry.TryGetProperty("name", out var nameField);
        string? name = Text(nameField)?.Trim();
        if (nameField.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && name is null)
            Reject("name", "Esperado um nome em texto.");

        string SingleLine(string key, string fallback)
        {
            var field = Option(key);
            if (field.ValueKind == JsonValueKind.Undefined)
                return fallback;

            string? text = Text(field)?.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ');
            if (text is { Length: > 128 })
                text = text[..128];

            if (!string.IsNullOrWhiteSpace(text))
                return text.Trim();

            Reject($"config.{key}", "Esperado texto não vazio.");
            return fallback;
        }

        int Number(string key, int fallback, int maximum)
        {
            var field = Option(key);
            if (field.ValueKind == JsonValueKind.Undefined && fallback <= maximum)
                return fallback;
            if (field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out var value)
                && value >= 1 && value <= maximum && double.IsInteger(value))
                return (int)value;

            Reject($"config.{key}", $"Esperado um número inteiro entre 1 e {maximum}.");
            return fallback;
        }

        bool Flag(string key)
        {
            var kind = Option(key).ValueKind;
            if (kind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                Reject($"config.{key}", "Esperado true ou false.");
            return kind == JsonValueKind.True;
        }

        var modeField = Option("gameMode");
        string? mode = modeField.ValueKind == JsonValueKind.Undefined ? "casual" : Text(modeField);
        if (mode is not ("casual" or "competitive" or "wingman" or "deathmatch" or "retakes"))
            Reject("config.gameMode", "Modo de jogo desconhecido.");

        var addons = WorkshopIds(Option("workshopAddonIds"));
        if (addons is null)
            Reject("config.workshopAddonIds", "Esperada uma lista de IDs positivos ou texto separado por vírgulas.");

        foreach (string key in new[] { "password", "customOptions" })
        {
            if (Option(key).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String))
                Reject($"config.{key}", "Esperado texto.");
        }

        // Defaults follow the original array position, including earlier rejected entries.
        string hostname = SingleLine("hostname", "Meu Servidor CS2");
        string map = SingleLine("map", "de_mirage");
        int port = Number("port", 27015 + index, 65535);
        int maxPlayers = Number("maxPlayers", 12, 64);
        int tickrate = Number("tickrate", 64, 1000);
        bool autoStart = Flag("startAutomatically");
        bool forceDownload = Flag("workshopForceDownload");

        if (diagnostics.Count != initialCount || mode is null || addons is null)
            return null;

        return new CatalogInstance(id,
            string.IsNullOrEmpty(name) ? $"Servidor {index + 1}" : name,
            hostname == "Meu Servidor CS2" ? $"Servidor CS2 {index + 1}" : hostname,
            map, mode, port, maxPlayers, tickrate, autoStart, addons, forceDownload);
    }

    private static string? Text(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            // An unpaired JSON surrogate must not discard the other entries.
            return null;
        }
    }

    private static IReadOnlyList<string>? WorkshopIds(JsonElement field)
    {
        if (field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return [];

        IEnumerable<string?>? items = field.ValueKind switch
        {
            JsonValueKind.String => Text(field)?.Split(','),
            JsonValueKind.Array => field.EnumerateArray().Select(item =>
                item.ValueKind == JsonValueKind.Number ? item.GetRawText() : Text(item)),
            _ => null
        };
        if (items is null)
            return null;

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is null)
                return null;
            string id = item.Trim();
            if (id.Length == 0)
                continue;
            if (id[0] == '0' || !id.All(char.IsAsciiDigit))
                return null;
            if (seen.Add(id))
                ids.Add(id);
        }
        return ids.AsReadOnly();
    }
}
