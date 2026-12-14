using System.Text.Json;
using System.Text.RegularExpressions;

namespace CS2Servers.Core.Operations;

public sealed record ConnectedPlayer(
    int? UserId,
    string Name,
    string? SteamId,
    string? ConnectedDuration,
    int? PingMs,
    bool IsBot)
{
    public string SteamIdDisplay => IsBot ? "BOT" : (string.IsNullOrWhiteSpace(SteamId) ? "Desconhecido" : SteamId);
    public string DurationDisplay => string.IsNullOrWhiteSpace(ConnectedDuration) ? "Desconhecido" : ConnectedDuration;
    public string PingDisplay => PingMs.HasValue ? $"{PingMs.Value} ms" : "Desconhecido";
    public string UserIdDisplay => UserId.HasValue ? UserId.Value.ToString() : "—";
    public bool CanKick => UserId.HasValue;
    public bool CanBan => !IsBot && (UserId.HasValue || !string.IsNullOrWhiteSpace(SteamId));
}

public sealed record PlayerQueryResult(
    IReadOnlyList<ConnectedPlayer> Players,
    bool IsParsed,
    string Format,
    string Message);

public sealed record ServerStatusTelemetry(
    string? Map,
    int? Humans,
    int? Bots,
    bool? IsHibernating,
    string Source);

public static partial class PlayerStatusParser
{
    [GeneratedRegex(@"^#\s*(\d+)(?:\s+\d+)?\s+""([^""]*)""\s+(.*)$")]
    private static partial Regex HashPlayerLineRegex();

    [GeneratedRegex(@"^\s*(\d+)\s+(BOT|\[NoChan\]|\d+:\d+(?::\d+)?)\s+(\d+)\s+\d+\s+(\S+)\s+\d+(?:\s+\S+|\S*)\s+(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Cs2PlayerLineRegex();

    [GeneratedRegex(@"\b(STEAM_[01]:[01]:\d+|\[U:1:\d+\]|7656119\d{10}|BOT)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SteamIdTokenRegex();

    [GeneratedRegex(@"(?<!\S)(\d{1,3}:\d{2}(?::\d{2})?)(?!\S)")]
    private static partial Regex DurationTokenRegex();

    [GeneratedRegex(@"players\s*:\s*(\d+)\s+humans?(?:,\s*(\d+)\s+bots?)?", RegexOptions.IgnoreCase)]
    private static partial Regex StatusPlayersSummaryRegex();

    [GeneratedRegex(@"loaded spawngroup\(\s*1\)\s*:\s*SV:\s*\[1:\s*([a-zA-Z0-9_/-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StatusSpawngroupMapRegex();

    public static PlayerQueryResult Parse(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
            return new PlayerQueryResult([], false, "empty", "Resposta vazia do servidor.");

        string joined = string.Join('\n', lines).Trim();
        if (joined.StartsWith('{') || joined.StartsWith('['))
        {
            var jsonResult = TryParseJson(joined);
            if (jsonResult is not null)
                return jsonResult;
        }

        return ParseTextStatus(lines);
    }

    public static ServerStatusTelemetry? TryParseServerTelemetry(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return null;

        string joined = string.Join('\n', lines).Trim();
        if (joined.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(joined);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("server", out var server) &&
                    server.ValueKind == JsonValueKind.Object)
                {
                    string? addon = ReadString(server, "addon");
                    string? rawMap = ReadString(server, "map");
                    string? map = CS2Servers.Core.Maps.SteamWorkshopService.IsValidWorkshopId(addon)
                        ? $"workshop:{addon}"
                        : rawMap;
                    int? humans = ReadInt(server, "clients_human");
                    int? bots = ReadInt(server, "clients_bot");
                    bool? hibernating = ReadBool(server, "hibernating");
                    if (map is not null || humans.HasValue || bots.HasValue || hibernating.HasValue)
                        return new ServerStatusTelemetry(map, humans, bots, hibernating, "status_json");
                }
            }
            catch (JsonException) { }
        }

        string? textMap = null;
        int? textHumans = null;
        int? textBots = null;
        bool? textHibernating = null;

        foreach (string raw in lines)
        {
            string line = raw.Trim();
            var pm = StatusPlayersSummaryRegex().Match(line);
            if (pm.Success)
            {
                if (int.TryParse(pm.Groups[1].Value, out int h)) textHumans = h;
                if (pm.Groups[2].Success && int.TryParse(pm.Groups[2].Value, out int b)) textBots = b;
                if (line.Contains("(not hibernating)", StringComparison.OrdinalIgnoreCase))
                    textHibernating = false;
                else if (line.Contains("(hibernating)", StringComparison.OrdinalIgnoreCase))
                    textHibernating = true;
            }

            if (textMap is null)
            {
                var mm = StatusSpawngroupMapRegex().Match(line);
                if (mm.Success)
                    textMap = mm.Groups[1].Value;
            }
        }

        return textMap is not null || textHumans.HasValue || textBots.HasValue || textHibernating.HasValue
            ? new ServerStatusTelemetry(textMap, textHumans, textBots, textHibernating, "status")
            : null;
    }

    private static PlayerQueryResult? TryParseJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement playersElem = default;
            bool foundArray = false;

            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("players", out playersElem) && playersElem.ValueKind == JsonValueKind.Array)
                    foundArray = true;
                else if (doc.RootElement.TryGetProperty("clients", out playersElem) && playersElem.ValueKind == JsonValueKind.Array)
                    foundArray = true;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                playersElem = doc.RootElement;
                foundArray = true;
            }

            if (!foundArray) return null;

            var list = new List<ConnectedPlayer>();
            foreach (var item in playersElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int? userId = ReadInt(item, "userid") ?? ReadInt(item, "id");
                string name = ReadString(item, "name") ?? "(sem nome)";
                bool isBot = ReadBool(item, "bot") == true || ReadBool(item, "is_bot") == true;
                string? steamId = ReadString(item, "steamid64") ?? ReadString(item, "steamid") ?? ReadString(item, "networkid");
                if (string.Equals(steamId, "BOT", StringComparison.OrdinalIgnoreCase))
                {
                    isBot = true;
                    steamId = null;
                }
                else if (steamId is "0" or "[I:0:0]")
                {
                    steamId = null;
                }

                string? duration = FormatDuration(item);
                int? ping = isBot ? null : ReadInt(item, "ping");
                if (ping < 0) ping = null;

                list.Add(new ConnectedPlayer(userId, name, steamId, duration, ping, isBot));
            }

            return new PlayerQueryResult(
                list,
                true,
                "status_json",
                list.Count == 0 ? "Nenhum jogador ligado." : $"{list.Count} jogador(es) confirmado(s) via status_json.");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PlayerQueryResult ParseTextStatus(IReadOnlyList<string> lines)
    {
        bool sawHeader = false;
        var list = new List<ConnectedPlayer>();

        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.Contains("---------players--------", StringComparison.OrdinalIgnoreCase)
                || (line.StartsWith('#') && line.Contains("userid", StringComparison.OrdinalIgnoreCase))
                || (line.Contains("id", StringComparison.OrdinalIgnoreCase) && line.Contains("time", StringComparison.OrdinalIgnoreCase) && line.Contains("ping", StringComparison.OrdinalIgnoreCase)))
            {
                sawHeader = true;
                continue;
            }

            if (line.StartsWith("#end", StringComparison.OrdinalIgnoreCase))
                continue;

            var hashMatch = HashPlayerLineRegex().Match(line);
            if (hashMatch.Success)
            {
                sawHeader = true;
                int? userId = int.TryParse(hashMatch.Groups[1].Value, out int uid) ? uid : null;
                string name = string.IsNullOrWhiteSpace(hashMatch.Groups[2].Value) ? "(sem nome)" : hashMatch.Groups[2].Value;
                string rest = hashMatch.Groups[3].Value;

                string? steamId = null;
                bool isBot = false;
                var steamMatch = SteamIdTokenRegex().Match(rest);
                if (steamMatch.Success)
                {
                    if (string.Equals(steamMatch.Groups[1].Value, "BOT", StringComparison.OrdinalIgnoreCase))
                        isBot = true;
                    else
                        steamId = steamMatch.Groups[1].Value;
                }

                string? duration = DurationTokenRegex().Match(rest) is { Success: true } dm ? dm.Groups[1].Value : null;
                int? ping = null;
                if (!isBot && duration is not null)
                {
                    int afterDur = rest.IndexOf(duration, StringComparison.Ordinal) + duration.Length;
                    var tokens = rest[afterDur..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (tokens.Length > 0 && int.TryParse(tokens[0], out int p) && p >= 0)
                        ping = p;
                }

                list.Add(new ConnectedPlayer(userId, name, steamId, duration, ping, isBot));
                continue;
            }

            var cs2Match = Cs2PlayerLineRegex().Match(line);
            if (cs2Match.Success)
            {
                sawHeader = true;
                int rawId = int.TryParse(cs2Match.Groups[1].Value, out int parsedId) ? parsedId : -1;
                string rawTime = cs2Match.Groups[2].Value;
                int rawPing = int.TryParse(cs2Match.Groups[3].Value, out int p) ? p : -1;
                string stateToken = cs2Match.Groups[4].Value;
                string tail = cs2Match.Groups[5].Value.Trim();

                bool isBot = rawTime.Equals("BOT", StringComparison.OrdinalIgnoreCase)
                    || tail.EndsWith(" bot", StringComparison.OrdinalIgnoreCase)
                    || rawTime == "[NoChan]";
                string name = ExtractQuotedOrTailName(tail, isBot);

                // Skip empty handshake slots (e.g. 65535 [NoChan] ... challenging ... '')
                if (stateToken.Equals("challenging", StringComparison.OrdinalIgnoreCase) && name == "(sem nome)")
                    continue;

                int? userId = rawId is >= 0 and < 65535 ? rawId : null;
                string? duration = isBot || rawTime == "[NoChan]" ? null : rawTime;
                int? ping = !isBot && rawPing >= 0 ? rawPing : null;

                list.Add(new ConnectedPlayer(userId, name, null, duration, ping, isBot));
            }
        }

        if (!sawHeader && list.Count == 0)
        {
            return new PlayerQueryResult([], false, "unrecognized", "Resposta do servidor sem tabela de jogadores reconhecível.");
        }

        return new PlayerQueryResult(
            list,
            true,
            "status",
            list.Count == 0 ? "Nenhum jogador ligado." : $"{list.Count} jogador(es) obtido(s) via status.");
    }

    private static string ExtractQuotedOrTailName(string tail, bool isBot)
    {
        if (isBot && tail.EndsWith(" bot", StringComparison.OrdinalIgnoreCase))
            tail = tail[..^4].TrimEnd();

        int firstQuote = tail.IndexOf('\'');
        int lastQuote = tail.LastIndexOf('\'');
        if (firstQuote >= 0 && lastQuote > firstQuote)
        {
            string inner = tail[(firstQuote + 1)..lastQuote];
            return string.IsNullOrWhiteSpace(inner) ? "(sem nome)" : inner;
        }
        return string.IsNullOrWhiteSpace(tail) ? "(sem nome)" : tail;
    }

    private static int? ReadInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int val)) return val;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int parsed)) return parsed;
        return null;
    }

    private static string? ReadString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String) return null;
        string? s = el.GetString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static bool? ReadBool(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static string? FormatDuration(JsonElement obj)
    {
        if (obj.TryGetProperty("time", out var t))
        {
            if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                return t.GetString()!.Trim();
            if (t.ValueKind == JsonValueKind.Number && t.TryGetDouble(out double secs) && secs >= 0)
            {
                var span = TimeSpan.FromSeconds(secs);
                return span.TotalHours >= 1
                    ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}"
                    : $"{span.Minutes:00}:{span.Seconds:00}";
            }
        }
        return ReadString(obj, "connected_time");
    }
}
