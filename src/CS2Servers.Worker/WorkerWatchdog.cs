using System.Diagnostics;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.SelfUpdate;

namespace CS2Servers.Worker;

public sealed class WorkerWatchdogSupervisor
{
    public static readonly TimeSpan[] BackoffSchedule =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60)
    ];

    public static readonly TimeSpan HealthyResetThreshold = TimeSpan.FromMinutes(5);

    private readonly string profileDirectory;
    private readonly Func<CancellationToken, Task<int>> childRunner;
    private readonly Func<TimeSpan, CancellationToken, Task> delayAsync;
    private readonly TimeProvider timeProvider;
    private readonly AutonomousSettingsStore settingsStore;
    private readonly WatchdogSuspensionStore suspensionStore;
    private readonly WorkerFileLogger logger;
    private readonly TimeSpan suspensionPollDelay;

    public WorkerWatchdogSupervisor(
        string profileDirectory,
        Func<CancellationToken, Task<int>>? childRunner = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        TimeProvider? timeProvider = null,
        WatchdogSuspensionStore? suspensionStore = null,
        TimeSpan? suspensionPollDelay = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.delayAsync = delayAsync ?? ((d, ct) => Task.Delay(d, ct));
        this.childRunner = childRunner ?? RunDefaultChildProcessAsync;
        settingsStore = new AutonomousSettingsStore(this.profileDirectory);
        this.suspensionStore = suspensionStore ?? new WatchdogSuspensionStore(this.profileDirectory, timeProvider: this.timeProvider);
        logger = new WorkerFileLogger(this.profileDirectory);
        this.suspensionPollDelay = suspensionPollDelay ?? TimeSpan.FromSeconds(1);
    }

    public List<TimeSpan> RecordedDelays { get; } = [];
    public int SuspensionWaitCount { get; private set; }

    public async Task<int> RunAsync(CancellationToken token = default)
    {
        logger.LogWorker("INFO", "Watchdog", $"Supervisor watchdog iniciado para perfil '{profileDirectory}'.");

        while (!token.IsCancellationRequested)
        {
            await WaitWhileSuspendedAsync(token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
                return 0;

            var settings = await settingsStore.LoadAsync(token).ConfigureAwait(false);
            var recovery = await settingsStore.LoadRecoveryAsync(token).ConfigureAwait(false);

            DateTimeOffset launchAt = timeProvider.GetUtcNow();
            int exitCode;
            try
            {
                exitCode = await childRunner(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return 0;
            }
            catch (Exception ex)
            {
                logger.LogWorker("ERROR", "Watchdog", $"Erro ao lançar processo Worker filho: {ex.Message}");
                exitCode = 1;
            }

            if (token.IsCancellationRequested)
                return 0;

            if (exitCode is 0 or 2)
            {
                await settingsStore.SaveRecoveryAsync(new WorkerRecoveryRecord(0, [], false, null, null), token).ConfigureAwait(false);
                logger.LogWorker("INFO", "Watchdog", exitCode == 0
                    ? "Worker encerrou normalmente (código 0). Watchdog concluído sem reinício."
                    : "Já existe outro Worker ativo para este perfil/base (código 2). Watchdog concluído.");
                return exitCode;
            }

            if (await suspensionStore.TryReadActiveAsync(token).ConfigureAwait(false) is { } activeLease)
            {
                logger.LogWorker("INFO", "Watchdog", $"Worker filho terminou (código {exitCode}) durante suspensão ativa do atualizador (lease {activeLease.LeaseId}). Watchdog cede saída para libertar binários.");
                return 0;
            }

            DateTimeOffset now = timeProvider.GetUtcNow();
            TimeSpan runtime = now - launchAt;
            var windowCutoff = now.AddMinutes(-settings.WorkerFailureWindowMinutes);

            var timestamps = runtime >= HealthyResetThreshold
                ? new List<DateTimeOffset>()
                : recovery.FailureTimestampsUtc.Where(t => t >= windowCutoff).ToList();

            timestamps.Add(now);
            int consecutive = timestamps.Count;

            if (!settings.RecoverWorkerAfterFailure)
            {
                await settingsStore.SaveRecoveryAsync(new WorkerRecoveryRecord(
                    consecutive,
                    timestamps,
                    false,
                    $"Saída inesperada com código {exitCode} (recuperação automática desativada).",
                    null), token).ConfigureAwait(false);
                logger.LogWorker("WARN", "Watchdog", $"Worker saiu inesperadamente (código {exitCode}), mas RecoverWorkerAfterFailure=false.");
                return exitCode;
            }

            if (consecutive >= settings.MaxWorkerRestartAttempts)
            {
                await settingsStore.SaveRecoveryAsync(new WorkerRecoveryRecord(
                    consecutive,
                    timestamps,
                    true,
                    $"Circuit breaker aberto após {consecutive} falhas na janela de {settings.WorkerFailureWindowMinutes} min (último código {exitCode}).",
                    now), token).ConfigureAwait(false);
                logger.LogWorker("FATAL", "Watchdog", $"Circuit breaker do Worker ativado ({consecutive}/{settings.MaxWorkerRestartAttempts}). Reinício bloqueado.");
                return 3;
            }

            TimeSpan delay = BackoffSchedule[Math.Min(consecutive - 1, BackoffSchedule.Length - 1)];
            RecordedDelays.Add(delay);
            await settingsStore.SaveRecoveryAsync(new WorkerRecoveryRecord(
                consecutive,
                timestamps,
                false,
                $"Saída inesperada código {exitCode}; reinício #{consecutive} em {delay.TotalSeconds:F0}s.",
                null), token).ConfigureAwait(false);

            logger.LogWorker("WARN", "Watchdog", $"Worker terminou inesperadamente (código {exitCode}). A reiniciar em {delay.TotalSeconds:F0}s (tentativa {consecutive}/{settings.MaxWorkerRestartAttempts}).");
            try
            {
                await delayAsync(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return 0;
            }
        }

        return 0;
    }

    private async Task WaitWhileSuspendedAsync(CancellationToken token)
    {
        bool logged = false;
        while (!token.IsCancellationRequested)
        {
            var lease = await suspensionStore.TryReadActiveAsync(token).ConfigureAwait(false);
            if (lease is null)
            {
                if (logged)
                    logger.LogWorker("INFO", "Watchdog", "Suspensão do atualizador libertada. A retomar supervisão normal.");
                return;
            }

            SuspensionWaitCount++;
            if (!logged)
            {
                logged = true;
                logger.LogWorker("INFO", "Watchdog", $"Watchdog suspenso pelo atualizador PID {lease.OwnerPid} (alvo {lease.TargetVersion}, lease {lease.LeaseId}).");
            }

            try
            {
                await delayAsync(suspensionPollDelay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task<int> RunDefaultChildProcessAsync(CancellationToken token)
    {
        string exePath = Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, "CS2Servers.Worker.exe");

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"--data-dir \"{profileDirectory}\"",
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        using var proc = Process.Start(psi)
            ?? throw new IOException($"Falha ao iniciar processo Worker filho: '{exePath}'.");

        try
        {
            await proc.WaitForExitAsync(token).ConfigureAwait(false);
            return proc.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: false);
            }
            catch { }
            throw;
        }
    }
}
