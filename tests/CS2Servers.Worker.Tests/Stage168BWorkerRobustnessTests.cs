using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;
using CS2Servers.Worker;
using CS2Servers.Worker.Ipc;

namespace CS2Servers.Worker.Tests;

public sealed class Stage168BWorkerRobustnessTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage168b-wrk-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    [Fact]
    public async Task Watchdog_RecoversCrashedWorkerWithBackoff_AndStopsOnExitZero()
    {
        Directory.CreateDirectory(root);
        int runCount = 0;
        var supervisor = new WorkerWatchdogSupervisor(
            root,
            childRunner: _ =>
            {
                runCount++;
                return Task.FromResult(runCount < 3 ? 1 : 0); // Fail twice, then clean exit 0
            },
            delayAsync: (_, _) => Task.CompletedTask);

        int code = await supervisor.RunAsync();
        Assert.Equal(0, code);
        Assert.Equal(3, runCount);
        Assert.Equal(2, supervisor.RecordedDelays.Count);
        Assert.Equal(WorkerWatchdogSupervisor.BackoffSchedule[0], supervisor.RecordedDelays[0]);
        Assert.Equal(WorkerWatchdogSupervisor.BackoffSchedule[1], supervisor.RecordedDelays[1]);
    }

    [Fact]
    public async Task Worker_HandlesBrokenIpcClientPipe_PreservesManuallyStopped_AndResetsCircuitBreaker()
    {
        Directory.CreateDirectory(root);

        // Mark inst-manual as ManuallyStopped before Worker boot (Scenario 19)
        var intents = new OperationalIntentStore(root);
        await intents.SetIntentAsync("inst-manual", ServerOperationalIntent.ManuallyStopped, "Parada pelo utilizador");

        await using var engine = new WorkerRuntimeEngine(root);
        await engine.StartAsync();

        await using var ipc = new NamedPipeIpcServer(engine);
        ipc.Start();

        // Scenario 2: Start event stream then drop client unexpectedly — Worker stays unaffected
        await using (var abruptClient = new WorkerIpcClient(root))
        {
            abruptClient.StartEventSubscription(autoReconnect: false);
            await Task.Delay(250);
        }

        await using var client = new WorkerIpcClient(root);
        var status = await client.SendAsync<WorkerStatusDto>(IpcCommands.Ping);
        Assert.True(status.IsOnline);

        var loadedIntents = await intents.LoadAsync();
        Assert.Equal(ServerOperationalIntent.ManuallyStopped, loadedIntents.Intents["inst-manual"].Intent);

        // Scenario 6: Circuit breaker reset command works cleanly over IPC
        var resetResp = await client.SendAsync<GenericActionResponse>(
            IpcCommands.ResetCircuitBreaker,
            new InstanceCommandRequest("inst-manual"));
        Assert.True(resetResp.Succeeded);
    }

    [Fact]
    public async Task WorkerHostedService_HonorsStopServersFlag_WhenRequestedViaShutdown()
    {
        Directory.CreateDirectory(root);
        await using var engine = new WorkerRuntimeEngine(root);
        var hostLifetime = new FakeHostApplicationLifetime();
        using var hosted = new WorkerHostedService(engine, hostLifetime, stopServersOnExit: false);

        using var cts = new CancellationTokenSource();
        await hosted.StartAsync(cts.Token);
        Assert.False(hosted.StopServersOnExit);

        engine.RequestShutdown(stopServers: true, "Paragem de servidores pedida por IPC");
        Assert.True(hostLifetime.StopRequested);
        Assert.True(hosted.StopServersOnExit);

        await hosted.StopAsync(CancellationToken.None);
    }

    private sealed class FakeHostApplicationLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopped = new();
        public bool StopRequested { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopped.Token;
        public CancellationToken ApplicationStopped => stopped.Token;
        public void StopApplication()
        {
            StopRequested = true;
            stopped.Cancel();
        }
    }
}
