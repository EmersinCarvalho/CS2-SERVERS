using System.Text.Json;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Governance;
using CS2Servers.Core.Operations;

namespace CS2Servers.Worker.Tests;

public sealed class WorkerCpuTelemetryRegressionTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "worker-cpu-reg-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class DummyPortProbe : IPortProbe
    {
        public bool IsPortInUse(int port) => false;
    }

    private sealed class DummyInspector : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    private sealed class DummyAutostartRunner : IProcessRunner
    {
        public Task<int> RunAsync(string fileName, string workingDirectory, IReadOnlyList<string> arguments, Action<string> onOutput, CancellationToken token)
            => Task.FromResult(1);
    }

    private async Task<string> SeedProfileAsync(string tag, AutonomousOperationProfile profile)
    {
        string profDir = Path.Combine(root, "prof-" + tag);
        string instRoot = Path.Combine(root, "inst-" + tag);
        Directory.CreateDirectory(profDir);
        Directory.CreateDirectory(instRoot);

        var inst = new Installation(instRoot, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllBytes(inst.Executable, [1, 2, 3]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
        File.WriteAllText(inst.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"27459479\"\n}");
        await InstallationPathConfig.SaveSelectedRootAsync(instRoot, profDir);

        string govJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 2,
            SelectedProfile = profile.ToString(),
            HasExplicitProfileChoice = true
        });
        await File.WriteAllTextAsync(Path.Combine(profDir, "governance-settings.json"), govJson);
        return profDir;
    }

    [Theory]
    [InlineData(AutonomousOperationProfile.Manual)]
    [InlineData(AutonomousOperationProfile.Assisted)]
    [InlineData(AutonomousOperationProfile.ConservativeAutonomous)]
    public async Task WorkerRuntimeEngine_EmitsWorkerStatusChanged_WithRealCpuPercent_AcrossAllProfiles(AutonomousOperationProfile profile)
    {
        string profDir = await SeedProfileAsync(profile.ToString(), profile);
        await using var engine = new WorkerRuntimeEngine(
            profDir,
            customPortProbe: new DummyPortProbe(),
            customProcessInspector: new DummyInspector(),
            customAutostartRunner: new DummyAutostartRunner());

        var statuses = new List<WorkerStatusDto>();
        var sync = new object();
        engine.EventEmitted += evt =>
        {
            if (evt.Kind == IpcEventKind.WorkerStatusChanged && !string.IsNullOrWhiteSpace(evt.PayloadJson))
            {
                var dto = JsonSerializer.Deserialize<WorkerStatusDto>(evt.PayloadJson, new JsonSerializerOptions
                {
                    Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
                });
                if (dto is not null)
                {
                    lock (sync) statuses.Add(dto);
                }
            }
        };

        await engine.StartAsync();

        // Wait for at least one periodic sample after initial startup tick (~1s due time)
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            lock (sync)
            {
                if (statuses.Any(s => s.CpuPercent.HasValue))
                    break;
            }
            await Task.Delay(50);
        }

        WorkerStatusDto? withCpu;
        lock (sync) withCpu = statuses.LastOrDefault(s => s.CpuPercent.HasValue);

        Assert.NotNull(withCpu);
        Assert.InRange(withCpu!.CpuPercent!.Value, 0.0, 100.0);
        Assert.True(withCpu.PrivateMemoryMb > 0);
    }

    [Fact]
    public async Task WorkerRuntimeEngine_SkipsPeriodicStatusEvents_WhenIpcHasNoSubscribers()
    {
        string profDir = await SeedProfileAsync("nosub", AutonomousOperationProfile.Manual);
        await using var engine = new WorkerRuntimeEngine(
            profDir,
            customPortProbe: new DummyPortProbe(),
            customProcessInspector: new DummyInspector(),
            customAutostartRunner: new DummyAutostartRunner());

        await engine.StartAsync();
        await Task.Delay(30);

        int emittedCount = 0;
        engine.EventEmitted += evt =>
        {
            if (evt.Kind == IpcEventKind.WorkerStatusChanged)
                Interlocked.Increment(ref emittedCount);
        };

        // Attached IPC server with 0 subscribers -> skip event emission completely
        engine.SetIpcServerAttached(true);
        engine.UpdateSubscriberCount(0);
        engine.Observation!.SampleActiveInstancesAndManager([]);
        Assert.Equal(0, Volatile.Read(ref emittedCount));

        // As soon as Desktop subscribes -> emit immediately with fresh CPU%
        engine.UpdateSubscriberCount(1);
        engine.Observation.SampleActiveInstancesAndManager([]);
        Assert.Equal(1, Volatile.Read(ref emittedCount));
    }
}
