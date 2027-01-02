using System.Collections.Concurrent;
using System.Diagnostics;
using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Retake;

public sealed record RetakeTransitionOutcome(
    bool Succeeded,
    bool Cancelled,
    bool StayedInCurrentProfile,
    RetakeRuntimeProfileKind ResultingProfile,
    bool? BricsConfirmedLoaded,
    double DurationSeconds,
    string Message,
    string? ErrorDetail = null);

public sealed class RetakeTransitionManager
{
    private readonly InstanceLifecycleManager lifecycle;
    private readonly AutoRecoveryCoordinator autoRecovery;
    private readonly RconService rcon;
    private readonly Func<string, InstanceLaunchProfile?> resolveBaseProfile;
    private readonly Func<Installation?> resolveInstallation;
    private readonly Action<string, InstanceRuntimeLaunchOverlay?> setActiveOverlay;
    private readonly Action? notifySiteSync;
    private readonly TimeProvider timeProvider;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> instanceLocks = new(StringComparer.OrdinalIgnoreCase);

    public RetakeTransitionManager(
        InstanceLifecycleManager lifecycle,
        AutoRecoveryCoordinator autoRecovery,
        RconService rcon,
        Func<string, InstanceLaunchProfile?> resolveBaseProfile,
        Func<Installation?> resolveInstallation,
        Action<string, InstanceRuntimeLaunchOverlay?> setActiveOverlay,
        Action? notifySiteSync = null,
        TimeProvider? timeProvider = null)
    {
        this.lifecycle = lifecycle;
        this.autoRecovery = autoRecovery;
        this.rcon = rcon;
        this.resolveBaseProfile = resolveBaseProfile;
        this.resolveInstallation = resolveInstallation;
        this.setActiveOverlay = setActiveOverlay;
        this.notifySiteSync = notifySiteSync;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<RetakeTransitionOutcome> TransitionToProfileAsync(
        AutomaticRetakeInstanceConfigDto config,
        RetakeRuntimeProfileKind targetProfile,
        int? triggerRoomId,
        Func<AutomaticRetakeAutomationState, string, CancellationToken, Task>? onPhaseChanged,
        Func<CancellationToken, Task<bool>>? confirmStillNeededBeforeStop,
        Func<string, int?>? resolveConnectedPlayers,
        string reason,
        CancellationToken token = default)
    {
        var norm = AutomaticRetakeSettingsNormalizer.Normalize(config);
        var gate = instanceLocks.GetOrAdd(norm.InstanceId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, token).ConfigureAwait(false))
        {
            return new RetakeTransitionOutcome(
                false, false, true, targetProfile, null, 0,
                $"Já existe uma transição em curso para '{norm.InstanceId}'.");
        }

        var startedAt = timeProvider.GetUtcNow();
        var sw = Stopwatch.StartNew();
        bool recoverySuspended = false;

        try
        {
            var baseProfile = resolveBaseProfile(norm.InstanceId);
            if (baseProfile is null)
            {
                return new RetakeTransitionOutcome(
                    false, false, true, targetProfile, null, 0,
                    $"Instância '{norm.InstanceId}' não encontrada no perfil V2.");
            }

            var currentSnap = lifecycle.GetSnapshot(norm.InstanceId);
            bool isRunning = currentSnap.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready or InstanceLifecycleState.StartRequested;

            // Optional countdown warning when switching away from Retake with connected players.
            if (targetProfile == RetakeRuntimeProfileKind.CasualMix && isRunning && norm.WarnPlayersBeforeRestart && norm.RestartWarningSeconds > 0)
            {
                int? players = await ResolvePlayerCountSafelyAsync(baseProfile.Instance.Id, baseProfile.Instance.Port, resolveConnectedPlayers, token).ConfigureAwait(false);
                if (players is > 0)
                {
                    if (onPhaseChanged is not null)
                        await onPhaseChanged(AutomaticRetakeAutomationState.RestartCountdown, $"Contagem regressiva ({norm.RestartWarningSeconds}s) com {players.Value} jogador(es) no Retake.", token).ConfigureAwait(false);

                    bool proceeded = await RunCountdownAsync(baseProfile.Instance.Id, baseProfile.Instance.Port, norm.RestartWarningSeconds, confirmStillNeededBeforeStop, token).ConfigureAwait(false);
                    if (!proceeded)
                    {
                        return new RetakeTransitionOutcome(
                            true, true, true, RetakeRuntimeProfileKind.Retake, false,
                            ComputeDuration(startedAt, sw),
                            "Transição cancelada durante a contagem regressiva (reserva deixou de estar válida).");
                    }
                }
            }

            // Final confirmation immediately before stopping the process.
            if (confirmStillNeededBeforeStop is not null)
            {
                bool stillNeeded = await confirmStillNeededBeforeStop(token).ConfigureAwait(false);
                if (!stillNeeded)
                {
                    return new RetakeTransitionOutcome(
                        true, true, true,
                        targetProfile == RetakeRuntimeProfileKind.CasualMix ? RetakeRuntimeProfileKind.Retake : RetakeRuntimeProfileKind.CasualMix,
                        null,
                        ComputeDuration(startedAt, sw),
                        "Transição cancelada na confirmação final pré-reinício.");
                }
            }

            // Suspend auto-recovery ONLY for this planned restart so it is never treated as a crash.
            autoRecovery.SuspendForMaintenance([norm.InstanceId], $"Transição planeada para {targetProfile} ({reason}).");
            recoverySuspended = true;

            if (onPhaseChanged is not null)
                await onPhaseChanged(AutomaticRetakeAutomationState.Stopping, $"A parar servidor de forma controlada para mudar para {targetProfile}…", token).ConfigureAwait(false);

            autoRecovery.MarkIntentionalStop(norm.InstanceId);
            await lifecycle.StopAsync(norm.InstanceId, token).ConfigureAwait(false);
            notifySiteSync?.Invoke();

            // Wait briefly if process is still transitioning out.
            var stopDeadline = timeProvider.GetUtcNow().AddSeconds(15);
            while (timeProvider.GetUtcNow() < stopDeadline && !token.IsCancellationRequested)
            {
                var st = lifecycle.GetSnapshot(norm.InstanceId).State;
                if (st is InstanceLifecycleState.Stopped or InstanceLifecycleState.Failed or InstanceLifecycleState.Unknown)
                    break;
                await DelayAsync(TimeSpan.FromMilliseconds(200), token).ConfigureAwait(false);
            }

            // Apply ephemeral runtime overlay without touching instances.json.
            var overlay = RetakeProfileService.BuildOverlay(targetProfile, norm, baseProfile);
            setActiveOverlay(norm.InstanceId, targetProfile == RetakeRuntimeProfileKind.Original ? null : overlay);

            var startingState = targetProfile == RetakeRuntimeProfileKind.Retake
                ? AutomaticRetakeAutomationState.StartingRetake
                : AutomaticRetakeAutomationState.StartingCasual;
            if (onPhaseChanged is not null)
                await onPhaseChanged(startingState, $"A iniciar perfil {overlay.ProfileLabel}…", token).ConfigureAwait(false);

            var startSnap = await lifecycle.StartAsync(baseProfile, token).ConfigureAwait(false);
            if (startSnap.State == InstanceLifecycleState.Failed)
            {
                return new RetakeTransitionOutcome(
                    false, false, false, targetProfile, null,
                    ComputeDuration(startedAt, sw),
                    $"Falha ao iniciar servidor no perfil {overlay.ProfileLabel}.",
                    startSnap.ErrorMessage ?? startSnap.Message);
            }

            // Wait until CS2 reaches Ready within StartupTimeoutSeconds.
            bool ready = await WaitForReadyAsync(norm.InstanceId, TimeSpan.FromSeconds(norm.StartupTimeoutSeconds), token).ConfigureAwait(false);
            if (!ready)
            {
                var finalSnap = lifecycle.GetSnapshot(norm.InstanceId);
                return new RetakeTransitionOutcome(
                    false, false, false, targetProfile, null,
                    ComputeDuration(startedAt, sw),
                    $"Timeout/falha a aguardar prontidão do CS2 no perfil {overlay.ProfileLabel} (estado={finalSnap.State}).",
                    finalSnap.ErrorMessage ?? finalSnap.Message);
            }

            notifySiteSync?.Invoke();

            // Verify actual plugin state via RCON (never assume loaded merely because cs2.exe started).
            bool? bricsLoaded = await VerifyBricsLoadStateAsync(norm, baseProfile.Instance.Port, targetProfile, token).ConfigureAwait(false);
            double elapsed = ComputeDuration(startedAt, sw);

            if (targetProfile == RetakeRuntimeProfileKind.CasualMix && bricsLoaded == false)
            {
                return new RetakeTransitionOutcome(
                    false, false, false, targetProfile, false, elapsed,
                    $"Servidor iniciou em {overlay.ProfileLabel}, mas o plugin '{norm.BricsPluginName}' NÃO foi confirmado carregado via RCON.",
                    $"Plugin '{norm.BricsPluginName}' ausente ou com falha em css_plugins list.");
            }

            if (targetProfile == RetakeRuntimeProfileKind.Retake && bricsLoaded == true)
            {
                return new RetakeTransitionOutcome(
                    false, false, false, targetProfile, true, elapsed,
                    $"Servidor iniciou em Retake, mas o plugin '{norm.BricsPluginName}' ainda aparece carregado via RCON.",
                    $"Isolamento de plugin falhou para '{norm.BricsPluginName}'.");
            }

            string roomTag = triggerRoomId.HasValue ? $" (sala #{triggerRoomId.Value})" : "";
            return new RetakeTransitionOutcome(
                true, false, false, targetProfile, bricsLoaded, elapsed,
                $"Perfil {overlay.ProfileLabel} carregado e confirmado{roomTag} em {elapsed:0.0}s.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new RetakeTransitionOutcome(
                false, true, false, targetProfile, null,
                ComputeDuration(startedAt, sw),
                "Transição cancelada.");
        }
        catch (Exception ex)
        {
            return new RetakeTransitionOutcome(
                false, false, false, targetProfile, null,
                ComputeDuration(startedAt, sw),
                $"Erro durante transição para {targetProfile}: {ex.Message}",
                ex.Message);
        }
        finally
        {
            if (recoverySuspended)
                autoRecovery.ResumeAfterMaintenance([norm.InstanceId]);
            gate.Release();
        }
    }

    public async Task<bool?> VerifyBricsLoadStateAsync(
        AutomaticRetakeInstanceConfigDto config,
        int port,
        RetakeRuntimeProfileKind expectedProfile,
        CancellationToken token = default)
    {
        string bricsName = string.IsNullOrWhiteSpace(config.BricsPluginName) ? "Brics" : config.BricsPluginName.Trim();
        var install = resolveInstallation();
        if (install is null)
            return null;

        try
        {
            var metaList = await rcon.SendCommandAsync(config.InstanceId, port, "meta list", token).ConfigureAwait(false);
            IReadOnlyList<string> cssList;
            try
            {
                cssList = await rcon.SendCommandAsync(config.InstanceId, port, "css_plugins list", token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                cssList = [$"ERROR: {ex.Message}"];
            }

            var parsed = PluginManagerService.ParseServerLoadStates(null, metaList, cssList);
            if (parsed.TryGetValue(bricsName, out var found))
                return found.State == PluginServerLoadState.ConfirmedLoaded;

            // If CounterStrikeSharp itself is unavailable/failed in Casual, Brics could not have loaded.
            if (parsed.ContainsKey("__css_runtime_failed__"))
                return false;

            // In Retake, if css_plugins responded cleanly (or No plugins / Listing) and Brics is not listed -> confirmed NOT loaded.
            if (cssList.Count > 0)
                return false;

            return expectedProfile == RetakeRuntimeProfileKind.Retake ? false : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<int?> ResolvePlayerCountSafelyAsync(
        string instanceId,
        int port,
        Func<string, int?>? resolveConnectedPlayers,
        CancellationToken token)
    {
        int? observed = resolveConnectedPlayers?.Invoke(instanceId);
        if (observed.HasValue)
            return observed.Value;

        try
        {
            var lines = await rcon.SendCommandAsync(instanceId, port, "status", token).ConfigureAwait(false);
            foreach (string line in lines)
            {
                int idx = line.IndexOf("players :", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string tail = line[(idx + 9)..].Trim();
                    string firstToken = tail.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                    if (int.TryParse(firstToken, out int humans))
                        return Math.Max(0, humans);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { }

        return null;
    }

    private async Task<bool> RunCountdownAsync(
        string instanceId,
        int port,
        int totalSeconds,
        Func<CancellationToken, Task<bool>>? confirmStillNeeded,
        CancellationToken token)
    {
        var steps = new List<int>();
        if (totalSeconds >= 10) steps.Add(totalSeconds);
        foreach (int mark in new[] { 5, 3, 2, 1 })
        {
            if (mark < totalSeconds) steps.Add(mark);
        }
        if (steps.Count == 0 && totalSeconds > 0) steps.Add(totalSeconds);

        await TrySayAsync(instanceId, port, "[MIXCS2] Uma partida está a ser preparada.", token).ConfigureAwait(false);
        await TrySayAsync(instanceId, port, $"[MIXCS2] Este servidor será reiniciado em {totalSeconds} segundos.", token).ConfigureAwait(false);
        await TrySayAsync(instanceId, port, "[MIXCS2] Agradecemos a tua participação no Retake!", token).ConfigureAwait(false);

        int remaining = totalSeconds;
        foreach (int mark in steps.Distinct().OrderByDescending(x => x))
        {
            if (mark < remaining)
            {
                await DelayAsync(TimeSpan.FromSeconds(remaining - mark), token).ConfigureAwait(false);
                remaining = mark;
                await TrySayAsync(instanceId, port, $"[MIXCS2] Reinício em {mark} segundo(s)...", token).ConfigureAwait(false);
            }

            if (confirmStillNeeded is not null && !await confirmStillNeeded(token).ConfigureAwait(false))
            {
                await TrySayAsync(instanceId, port, "[MIXCS2] Reinício cancelado. O Retake continua!", token).ConfigureAwait(false);
                return false;
            }
        }

        if (remaining > 0)
            await DelayAsync(TimeSpan.FromSeconds(remaining), token).ConfigureAwait(false);

        return true;
    }

    private async Task TrySayAsync(string instanceId, int port, string message, CancellationToken token)
    {
        try
        {
            await rcon.SendCommandAsync(instanceId, port, $"say {message}", token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { }
    }

    private async Task<bool> WaitForReadyAsync(string instanceId, TimeSpan timeout, CancellationToken token)
    {
        var deadline = timeProvider.GetUtcNow() + timeout;
        while (timeProvider.GetUtcNow() < deadline && !token.IsCancellationRequested)
        {
            var st = lifecycle.GetSnapshot(instanceId).State;
            if (st == InstanceLifecycleState.Ready)
                return true;
            if (st is InstanceLifecycleState.Failed or InstanceLifecycleState.Stopped or InstanceLifecycleState.ExternalConflict)
                return false;
            await DelayAsync(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
        }
        return false;
    }

    private Task DelayAsync(TimeSpan delay, CancellationToken token)
    {
        if (delay <= TimeSpan.Zero)
            return Task.CompletedTask;

        if (timeProvider == TimeProvider.System)
            return Task.Delay(delay, token);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ITimer? timer = null;
        var reg = token.Register(() =>
        {
            timer?.Dispose();
            tcs.TrySetCanceled(token);
        });
        timer = timeProvider.CreateTimer(_ =>
        {
            reg.Dispose();
            timer?.Dispose();
            tcs.TrySetResult();
        }, null, delay, Timeout.InfiniteTimeSpan);
        return tcs.Task;
    }

    private double ComputeDuration(DateTimeOffset startedAt, Stopwatch sw)
    {
        double fakeElapsed = (timeProvider.GetUtcNow() - startedAt).TotalSeconds;
        return timeProvider == TimeProvider.System ? sw.Elapsed.TotalSeconds : Math.Max(0, fakeElapsed);
    }
}
