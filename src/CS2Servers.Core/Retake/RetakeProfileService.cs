using CS2Servers.Contracts;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Integrations;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Retake;

public static class RetakeProfileService
{
    public static InstanceRuntimeLaunchOverlay BuildOverlay(
        RetakeRuntimeProfileKind profileKind,
        AutomaticRetakeInstanceConfigDto config,
        InstanceLaunchProfile baseProfile)
    {
        var norm = AutomaticRetakeSettingsNormalizer.Normalize(config);

        if (profileKind == RetakeRuntimeProfileKind.Original)
            return new InstanceRuntimeLaunchOverlay("Original");

        if (profileKind == RetakeRuntimeProfileKind.Retake)
        {
            var exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(norm.BricsPluginName))
                exclude.Add(norm.BricsPluginName);

            bool useNativeAlias = norm.FreeModeEngine == RetakeModeEngineKind.NativeCs2Retakes
                && string.Equals(norm.FreeGameMode, "retakes", StringComparison.OrdinalIgnoreCase);

            string effectiveMode = norm.FreeModeEngine == RetakeModeEngineKind.NativeCs2Retakes
                ? "retakes"
                : (string.IsNullOrWhiteSpace(norm.FreeGameMode) || norm.FreeGameMode == "retakes" ? "competitive" : norm.FreeGameMode);

            string? gameAlias = useNativeAlias ? "retakes" : null;
            string extraCfg = useNativeAlias
                ? AppendRetakeSafeDefaults(norm.RetakeCustomOptions)
                : (norm.RetakeCustomOptions ?? string.Empty);

            return new InstanceRuntimeLaunchOverlay(
                ProfileLabel: "Retake",
                GameMode: effectiveMode,
                GameAlias: gameAlias,
                Map: norm.RetakeInitialMap,
                Hostname: norm.RetakeHostname,
                MaxPlayers: norm.RetakeMaxPlayers,
                Password: norm.RetakePassword,
                ExtraCustomOptions: extraCfg,
                ReplaceCustomOptions: true,
                ExcludePluginNames: exclude);
        }

        // CasualMix profile: preserves original hostname, map, password, maxplayers, and custom options;
        // ensures BricsPlugin is loaded and excludes any external retake plugin when configured.
        var excludeInMix = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(norm.ExternalRetakePluginName))
            excludeInMix.Add(norm.ExternalRetakePluginName);

        string reservedMode = !string.IsNullOrWhiteSpace(norm.ReservedGameMode)
            ? norm.ReservedGameMode
            : baseProfile.Instance.GameMode;

        return new InstanceRuntimeLaunchOverlay(
            ProfileLabel: "Casual / MIX",
            GameMode: reservedMode,
            GameAlias: null,
            Map: null,
            Hostname: null,
            MaxPlayers: null,
            Password: null,
            ExtraCustomOptions: null,
            ReplaceCustomOptions: false,
            ExcludePluginNames: excludeInMix.Count > 0 ? excludeInMix : null);
    }

    public static RetakeValidationResultDto ValidateConfig(
        Installation? installation,
        InstanceLaunchProfile? baseProfile,
        AutomaticRetakeInstanceConfigDto config,
        SiteIntegrationDto? dotrakSite,
        int? mappedIntegrationId = null)
    {
        var norm = AutomaticRetakeSettingsNormalizer.Normalize(config);
        var errors = new List<string>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(norm.InstanceId))
            errors.Add("Identificador da instância inválido.");

        if (baseProfile is null)
            errors.Add("Instância não encontrada no perfil V2.");

        if (norm.Enabled)
        {
            if (dotrakSite is null || !dotrakSite.Enabled)
                errors.Add("Ative primeiro a integração com o Dotrak em Integrações.");
            else if (dotrakSite.IsPaused)
                warnings.Add("A integração Dotrak está pausada; retome-a para consultar reservas em tempo real.");

            int effectiveId = mappedIntegrationId ?? 0;
            if (effectiveId <= 0 && dotrakSite is not null)
            {
                var mapping = dotrakSite.Mappings.FirstOrDefault(m =>
                    string.Equals(m.ManagerInstanceId, norm.InstanceId, StringComparison.OrdinalIgnoreCase));
                effectiveId = mapping?.SiteServerId ?? 0;
            }

            if (!SiteIntegrationIdValidator.IsValid(effectiveId))
                errors.Add("Associe um ID Dotrak válido de 4 dígitos (1000–9999) a esta instância antes de ativar o Retake automático.");
        }

        if (!MapCatalogService.IsValidMapOrWorkshopReference(norm.RetakeInitialMap))
            errors.Add($"Mapa inicial de Retake inválido: '{norm.RetakeInitialMap}'.");

        if (installation is null || !Directory.Exists(installation.BaseDirectory))
        {
            errors.Add("Base CS2 não configurada ou diretório indisponível.");
        }
        else
        {
            var iso = InstancePluginRuntimeMaterializer.InspectPluginIsolation(installation, norm.InstanceId, norm.BricsPluginName);
            if (!iso.CanIsolateSafely)
            {
                if (norm.Enabled)
                    errors.Add(iso.Reason);
                else
                    warnings.Add(iso.Reason);
            }
            else if (iso.ExistsInSharedStore && !iso.ExistsInInstanceStore)
            {
                warnings.Add($"Plugin '{norm.BricsPluginName}' está na base partilhada; será isolado em runtime via +css_basepath sem mover ficheiros nem afetar outras instâncias.");
            }

            if (norm.FreeModeEngine == RetakeModeEngineKind.NativeCs2Retakes)
            {
                string retakeCfg = Path.Combine(installation.BaseDirectory, "game", "csgo", "cfg", "gamemode_retakecasual.cfg");
                if (!File.Exists(retakeCfg))
                    warnings.Add("Ficheiro nativo 'gamemode_retakecasual.cfg' não encontrado na base CS2. Considere validar o modo ou usar um plugin Retake externo.");
            }
            else if (string.IsNullOrWhiteSpace(norm.ExternalRetakePluginName))
            {
                errors.Add("Informe o nome do plugin Retake externo quando o modo externo estiver selecionado.");
            }
        }

        bool isValid = errors.Count == 0;
        string summary = isValid
            ? (warnings.Count == 0
                ? "Configuração válida e pronta para isolamento seguro por instância."
                : $"Configuração válida com {warnings.Count} aviso(s).")
            : $"{errors.Count} problema(s) impedem a ativação do Retake automático.";

        return new RetakeValidationResultDto(isValid, errors, warnings, summary);
    }

    private static string AppendRetakeSafeDefaults(string userOptions)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(userOptions))
            lines.Add(userOptions.Trim());

        if (!userOptions.Contains("mp_warmuptime", StringComparison.OrdinalIgnoreCase))
            lines.Add("mp_warmuptime 10");

        return string.Join('\n', lines);
    }
}
