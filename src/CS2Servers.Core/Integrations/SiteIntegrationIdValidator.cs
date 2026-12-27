using CS2Servers.Contracts;

namespace CS2Servers.Core.Integrations;

public static class SiteIntegrationIdValidator
{
    public const int MinSiteServerId = 1000;
    public const int MaxSiteServerId = 9999;

    public static bool IsValid(int siteServerId) =>
        siteServerId is >= MinSiteServerId and <= MaxSiteServerId;

    public static bool IsLegacyId(int siteServerId) =>
        siteServerId is > 0 and < MinSiteServerId;

    public static bool TryParseStrict(string? raw, out int value, out string? error)
    {
        value = 0;
        error = null;

        string trimmed = raw?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "Informe o ID Dotrak de 4 dígitos (1000–9999).";
            return false;
        }

        if (!trimmed.All(char.IsAsciiDigit) || !int.TryParse(trimmed, out int parsed))
        {
            error = "Use apenas 4 algarismos (1000–9999).";
            return false;
        }

        if (IsLegacyId(parsed))
        {
            error = $"ID legado (#{parsed}): informe o novo ID Dotrak de 4 dígitos (1000–9999).";
            return false;
        }

        if (!IsValid(parsed))
        {
            error = "O ID Dotrak deve estar entre 1000 e 9999.";
            return false;
        }

        value = parsed;
        return true;
    }

    public static IReadOnlyDictionary<string, string> ValidateMappings(IReadOnlyList<SiteInstanceMappingInput> mappings)
    {
        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var enabledBySiteId = new Dictionary<int, List<string>>();
        var allValidBySiteId = new Dictionary<int, List<string>>();

        foreach (var mapping in mappings)
        {
            if (string.IsNullOrWhiteSpace(mapping.ManagerInstanceId))
                continue;

            string instanceId = mapping.ManagerInstanceId.Trim();

            if (mapping.Enabled)
            {
                if (IsLegacyId(mapping.SiteServerId))
                {
                    errors[instanceId] = $"ID legado (#{mapping.SiteServerId}): informe o novo ID Dotrak de 4 dígitos (1000–9999).";
                    continue;
                }

                if (!IsValid(mapping.SiteServerId))
                {
                    errors[instanceId] = "Informe um ID Dotrak válido de 4 dígitos (1000–9999).";
                    continue;
                }

                if (!enabledBySiteId.TryGetValue(mapping.SiteServerId, out var enabledList))
                {
                    enabledList = [];
                    enabledBySiteId[mapping.SiteServerId] = enabledList;
                }
                enabledList.Add(instanceId);
            }

            if (IsValid(mapping.SiteServerId))
            {
                if (!allValidBySiteId.TryGetValue(mapping.SiteServerId, out var allList))
                {
                    allList = [];
                    allValidBySiteId[mapping.SiteServerId] = allList;
                }
                allList.Add(instanceId);
            }
        }

        foreach (var (siteId, instanceIds) in enabledBySiteId)
        {
            if (instanceIds.Count <= 1) continue;
            foreach (string id in instanceIds)
                errors[id] = $"ID Dotrak {siteId} duplicado nesta integração.";
        }

        foreach (var (siteId, instanceIds) in allValidBySiteId)
        {
            if (instanceIds.Count <= 1) continue;
            foreach (string id in instanceIds)
            {
                if (!errors.ContainsKey(id))
                    errors[id] = $"ID Dotrak {siteId} duplicado nesta integração.";
            }
        }

        return errors;
    }
}
