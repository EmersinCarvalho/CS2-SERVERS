using CS2Servers.Worker.Ipc;
using Microsoft.Extensions.Hosting;

namespace CS2Servers.Worker;

internal sealed class WorkerHostedService : BackgroundService
{
    private readonly WorkerRuntimeEngine engine;
    private readonly NamedPipeIpcServer ipcServer;
    private readonly IHostApplicationLifetime lifetime;
    private volatile bool stopServersOnExit;

    internal bool StopServersOnExit => stopServersOnExit;

    public WorkerHostedService(
        WorkerRuntimeEngine engine,
        IHostApplicationLifetime lifetime,
        bool stopServersOnExit = false)
    {
        this.engine = engine;
        this.lifetime = lifetime;
        this.stopServersOnExit = stopServersOnExit;
        ipcServer = new NamedPipeIpcServer(engine);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        engine.ShutdownRequested += stopServers =>
        {
            if (stopServers)
                stopServersOnExit = true;
            lifetime.StopApplication();
        };
        await engine.StartAsync(stoppingToken).ConfigureAwait(false);
        ipcServer.Start();

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await ipcServer.DisposeAsync().ConfigureAwait(false);
        await engine.DisposeAsync(stopServersOnExit).ConfigureAwait(false);
    }
}
