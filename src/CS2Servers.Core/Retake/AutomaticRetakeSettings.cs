using CS2Servers.Contracts;

namespace CS2Servers.Core.Retake;

public static class AutomaticRetakeSettingsNormalizer
{
    public const string DefaultRetakeHostname = "[MIXCS2.PT] RETAKE | Portugal";
    public const string DefaultRetakeMap = "de_mirage";
    public const string DefaultBricsPluginName = "Brics";

    public static AutomaticRetakeInstanceConfigDto Normalize(AutomaticRetakeInstanceConfigDto input)
    {
        ArgumentNullException.ThrowIfNull(input);

        string instanceId = (input.InstanceId ?? string.Empty).Trim();
        string freeMode = string.IsNullOrWhiteSpace(input.FreeGameMode) ? "retakes" : input.FreeGameMode.Trim().ToLowerInvariant();
        string reservedMode = string.IsNullOrWhiteSpace(input.ReservedGameMode) ? string.Empty : input.ReservedGameMode.Trim().ToLowerInvariant();
        string bricsName = string.IsNullOrWhiteSpace(input.BricsPluginName) ? DefaultBricsPluginName : input.BricsPluginName.Trim();
        string extRetake = string.IsNullOrWhiteSpace(input.ExternalRetakePluginName) ? string.Empty : input.ExternalRetakePluginName.Trim();
        string retakeMap = string.IsNullOrWhiteSpace(input.RetakeInitialMap) ? DefaultRetakeMap : input.RetakeInitialMap.Trim();
        string retakeHostname = string.IsNullOrWhiteSpace(input.RetakeHostname) ? DefaultRetakeHostname : input.RetakeHostname.Trim();
        if (retakeHostname.Length > 120)
            retakeHostname = retakeHostname[..120];

        return input with
        {
            InstanceId = instanceId,
            FreeGameMode = freeMode,
            ReservedGameMode = reservedMode,
            BricsPluginName = bricsName,
            ExternalRetakePluginName = extRetake,
            RetakeInitialMap = retakeMap,
            RetakeHostname = retakeHostname,
            RetakeMaxPlayers = Math.Clamp(input.RetakeMaxPlayers <= 0 ? 10 : input.RetakeMaxPlayers, 2, 64),
            RetakePassword = input.RetakePassword ?? string.Empty,
            RetakeCustomOptions = input.RetakeCustomOptions ?? string.Empty,
            PollIntervalNoRoomSeconds = Math.Clamp(input.PollIntervalNoRoomSeconds <= 0 ? 15 : input.PollIntervalNoRoomSeconds, 3, 300),
            PollIntervalRoomActiveSeconds = Math.Clamp(input.PollIntervalRoomActiveSeconds <= 0 ? 10 : input.PollIntervalRoomActiveSeconds, 2, 300),
            PollIntervalRoomAlmostFullSeconds = Math.Clamp(input.PollIntervalRoomAlmostFullSeconds <= 0 ? 5 : input.PollIntervalRoomAlmostFullSeconds, 2, 120),
            PollIntervalRoomFullSeconds = Math.Clamp(input.PollIntervalRoomFullSeconds <= 0 ? 3 : input.PollIntervalRoomFullSeconds, 1, 60),
            RestartWarningSeconds = Math.Clamp(input.RestartWarningSeconds < 0 ? 10 : input.RestartWarningSeconds, 0, 120),
            PostCloseWaitSeconds = Math.Clamp(input.PostCloseWaitSeconds < 0 ? 30 : input.PostCloseWaitSeconds, 0, 300),
            MaxRecoveryAttempts = Math.Clamp(input.MaxRecoveryAttempts <= 0 ? 3 : input.MaxRecoveryAttempts, 1, 10),
            StartupTimeoutSeconds = Math.Clamp(input.StartupTimeoutSeconds <= 0 ? 90 : input.StartupTimeoutSeconds, 20, 300),
            RequiredReleaseConfirmations = Math.Clamp(input.RequiredReleaseConfirmations <= 0 ? 2 : input.RequiredReleaseConfirmations, 1, 10)
        };
    }

    public static TimeSpan ResolvePollInterval(
        AutomaticRetakeInstanceConfigDto cfg,
        int? playerCount,
        int? maxPlayers,
        bool hasActiveRoom)
    {
        if (!hasActiveRoom)
            return TimeSpan.FromSeconds(cfg.PollIntervalNoRoomSeconds);

        int cap = maxPlayers is > 0 ? maxPlayers.Value : 10;
        int cur = playerCount ?? 0;

        if (cur >= cap)
            return TimeSpan.FromSeconds(cfg.PollIntervalRoomFullSeconds);
        if (cur >= Math.Max(1, cap - 2))
            return TimeSpan.FromSeconds(cfg.PollIntervalRoomAlmostFullSeconds);
        return TimeSpan.FromSeconds(cfg.PollIntervalRoomActiveSeconds);
    }
}
