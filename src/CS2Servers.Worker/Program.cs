using System.Runtime.InteropServices;
using CS2Servers.Core;
using CS2Servers.Core.Autonomous;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CS2Servers.Worker;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern bool AllocConsole();

    public static async Task<int> Main(string[] args)
    {
        bool diagnostic = args.Any(a => a.Equals("--diagnostic", StringComparison.OrdinalIgnoreCase) || a.Equals("--console", StringComparison.OrdinalIgnoreCase));
        bool stopOnExit = args.Any(a => a.Equals("--stop-servers-on-exit", StringComparison.OrdinalIgnoreCase));
        bool watchdog = args.Any(a => a.Equals("--watchdog", StringComparison.OrdinalIgnoreCase));
        string? explicitDataDir = ParseArgValue(args, "--data-dir");
        if (!string.IsNullOrWhiteSpace(explicitDataDir))
            Environment.SetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR", explicitDataDir);

        if (diagnostic && OperatingSystem.IsWindows())
        {
            if (!AttachConsole(-1))
                AllocConsole();
        }

        string profileDir = AppMetadata.GetProfileDirectory();
        var logger = new WorkerFileLogger(profileDir);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                logger.LogWorker("FATAL", "AppDomain", ex.ToString());
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            logger.LogWorker("ERROR", "TaskScheduler", e.Exception.ToString());
            e.SetObserved();
        };

        if (watchdog)
        {
            using var watchdogCts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                watchdogCts.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;
            try
            {
                var supervisor = new WorkerWatchdogSupervisor(profileDir);
                return await supervisor.RunAsync(watchdogCts.Token).ConfigureAwait(false);
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }
        }

        try
        {
            var builder = Host.CreateApplicationBuilder(args);
            builder.Services.AddSingleton(_ => new WorkerRuntimeEngine(profileDir));
            builder.Services.AddHostedService(sp =>
                new WorkerHostedService(sp.GetRequiredService<WorkerRuntimeEngine>(), sp.GetRequiredService<IHostApplicationLifetime>(), stopOnExit));

            using var host = builder.Build();
            await host.RunAsync().ConfigureAwait(false);
            return 0;
        }
        catch (IOException ex)
        {
            logger.LogWorker("ERROR", "StartupLock", ex.Message);
            if (diagnostic) Console.Error.WriteLine($"[CS2Servers.Worker] {ex.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            logger.LogWorker("FATAL", "Host", ex.ToString());
            if (diagnostic) Console.Error.WriteLine($"[CS2Servers.Worker] Erro fatal: {ex.Message}");
            return 1;
        }
    }

    private static string? ParseArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
