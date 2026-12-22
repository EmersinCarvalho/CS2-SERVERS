using System.Net;
using System.Text;
using System.Text.Json;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class ExtensionVerificationPersistenceTests : IDisposable
{
    private readonly string rootA = Path.Combine(Path.GetTempPath(), "cs2v2-verif-a-" + Guid.NewGuid().ToString("N"));
    private readonly string rootB = Path.Combine(Path.GetTempPath(), "cs2v2-verif-b-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        foreach (var d in new[] { rootA, rootB })
        {
            if (Directory.Exists(d))
                try { Directory.Delete(d, true); } catch { }
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(responder(request));
        }
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static Installation PrepareFakeBaseWithFrameworks(string root, string mmVersion = "2.0.0.1494", string cssVersion = "v1.0.381")
    {
        var inst = new Installation(root);
        inst.PrepareRoot();
        string csgo = Path.Combine(inst.BaseDirectory, "game", "csgo");
        string addons = Path.Combine(csgo, "addons");
        Directory.CreateDirectory(Path.Combine(addons, "metamod", "bin", "win64"));
        Directory.CreateDirectory(Path.Combine(addons, "counterstrikesharp", "bin", "win64"));
        File.WriteAllBytes(Path.Combine(addons, "metamod", "bin", "win64", "metamod.2.cs2.dll"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(addons, "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(csgo, "gameinfo.gi"), "SearchPaths {\n Game csgo/addons/metamod\n Game csgo\n}\n");

        var state = new Dictionary<FrameworkKind, object>
        {
            [FrameworkKind.MetamodSource] = new { Version = mmVersion, PluginApiVersion = 17, InstalledAtUtc = DateTimeOffset.UtcNow },
            [FrameworkKind.CounterStrikeSharp] = new { Version = cssVersion, PluginApiVersion = 17, InstalledAtUtc = DateTimeOffset.UtcNow }
        };
        File.WriteAllText(Path.Combine(inst.Root, "extensions-state.json"), JsonSerializer.Serialize(state));
        return inst;
    }

    private static HttpResponseMessage BuildFrameworkApiResponse(HttpRequestMessage req, bool failAll = false, string mmTag = "2.0.0.1494", string cssTag = "v1.0.381")
    {
        if (failAll)
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        string url = req.RequestUri?.ToString() ?? "";
        if (url.Contains("roflmuffin/CounterStrikeSharp/releases/latest", StringComparison.OrdinalIgnoreCase))
        {
            return JsonOk($$"""
            {
              "tag_name": "{{cssTag}}",
              "draft": false,
              "prerelease": false,
              "assets": [
                {
                  "name": "counterstrikesharp-with-runtime-windows-{{cssTag}}.zip",
                  "browser_download_url": "https://github.com/roflmuffin/CounterStrikeSharp/releases/download/{{cssTag}}/counterstrikesharp-with-runtime-windows-{{cssTag}}.zip"
                }
              ]
            }
            """);
        }
        if (url.Contains("roflmuffin/CounterStrikeSharp/releases", StringComparison.OrdinalIgnoreCase))
        {
            return JsonOk($$"""
            [
              {
                "tag_name": "{{cssTag}}",
                "draft": false,
                "prerelease": false,
                "assets": [
                  {
                    "name": "counterstrikesharp-with-runtime-windows-{{cssTag}}.zip",
                    "browser_download_url": "https://github.com/roflmuffin/CounterStrikeSharp/releases/download/{{cssTag}}/counterstrikesharp-with-runtime-windows-{{cssTag}}.zip"
                  }
                ]
              }
            ]
            """);
        }
        if (url.Contains("alliedmodders/metamod-source/releases", StringComparison.OrdinalIgnoreCase))
        {
            return JsonOk($$"""
            [
              {
                "tag_name": "{{mmTag}}",
                "draft": false,
                "prerelease": true,
                "assets": [
                  {
                    "name": "mmsource-{{mmTag}}-windows.zip",
                    "browser_download_url": "https://github.com/alliedmodders/metamod-source/releases/download/{{mmTag}}/mmsource-{{mmTag}}-windows.zip"
                  }
                ]
              }
            ]
            """);
        }
        if (url.Contains("Source2ZE/CS2Fixes/releases", StringComparison.OrdinalIgnoreCase))
            return new HttpResponseMessage(HttpStatusCode.NotFound);

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task FrameworkVerification_PersistsAcrossRestart_IsolatesBases_InvalidatesOnChange_AndOverwritesOnFailure()
    {
        var instA = PrepareFakeBaseWithFrameworks(rootA, "2.0.0.1494", "v1.0.381");
        var instB = PrepareFakeBaseWithFrameworks(rootB, "2.0.0.1494", "v1.0.381");

        bool fail = false;
        string mmTag = "2.0.0.1494";
        var handler = new StubHttpHandler(req => BuildFrameworkApiResponse(req, fail, mmTag, "v1.0.381"));
        var http = new HttpClient(handler);
        var svc1 = new FrameworkManagerService(http);

        // 1. Verify on Base A
        await svc1.CheckAndPersistReleasesAsync(instA);
        Assert.True(File.Exists(Path.Combine(instA.Root, "extensions-verification-state.json")));

        // 2. Simulate app restart with brand new service instance and zero HTTP calls
        int requestsBeforeInspect = handler.RequestCount;
        var svc2 = new FrameworkManagerService(http);
        var reloadedA = await svc2.InspectAsync(instA);
        Assert.Equal(requestsBeforeInspect, handler.RequestCount);

        var mmA = reloadedA.Single(f => f.Kind == FrameworkKind.MetamodSource);
        var cssA = reloadedA.Single(f => f.Kind == FrameworkKind.CounterStrikeSharp);
        Assert.Equal(ExtensionCheckOutcome.UpToDate, mmA.CheckOutcome);
        Assert.Equal("2.0.0.1494", mmA.AvailableVersion);
        Assert.NotNull(mmA.LastCheckedAtUtc);
        Assert.Equal(ExtensionCheckOutcome.UpToDate, cssA.CheckOutcome);
        Assert.Equal("v1.0.381", cssA.AvailableVersion);
        Assert.NotNull(cssA.LastCheckedAtUtc);

        // 3. Base B does NOT inherit Base A's result
        var inspectedB = await svc2.InspectAsync(instB);
        Assert.Equal(ExtensionCheckOutcome.NotChecked, inspectedB.Single(f => f.Kind == FrameworkKind.MetamodSource).CheckOutcome);

        // 4. Changing installed version on Base A invalidates prior result
        var newState = new Dictionary<FrameworkKind, object>
        {
            [FrameworkKind.MetamodSource] = new { Version = "2.0.0.1495", PluginApiVersion = 17, InstalledAtUtc = DateTimeOffset.UtcNow },
            [FrameworkKind.CounterStrikeSharp] = new { Version = "v1.0.381", PluginApiVersion = 17, InstalledAtUtc = DateTimeOffset.UtcNow }
        };
        File.WriteAllText(Path.Combine(instA.Root, "extensions-state.json"), JsonSerializer.Serialize(newState));
        var afterVerChange = await svc2.InspectAsync(instA);
        Assert.Equal(ExtensionCheckOutcome.NotChecked, afterVerChange.Single(f => f.Kind == FrameworkKind.MetamodSource).CheckOutcome);
        Assert.Equal(ExtensionCheckOutcome.UpToDate, afterVerChange.Single(f => f.Kind == FrameworkKind.CounterStrikeSharp).CheckOutcome);

        // 5. Verify again, then simulate failure -> MUST overwrite UpToDate with Failed!
        mmTag = "2.0.0.1495";
        await svc2.CheckAndPersistReleasesAsync(instA);
        var okAgain = await svc2.InspectAsync(instA);
        Assert.Equal(ExtensionCheckOutcome.UpToDate, okAgain.Single(f => f.Kind == FrameworkKind.MetamodSource).CheckOutcome);

        fail = true;
        await svc2.CheckAndPersistReleasesAsync(instA);
        var svc3 = new FrameworkManagerService(http);
        var afterFail = await svc3.InspectAsync(instA);
        var mmFail = afterFail.Single(f => f.Kind == FrameworkKind.MetamodSource);
        Assert.Equal(ExtensionCheckOutcome.Failed, mmFail.CheckOutcome);
        Assert.Null(mmFail.AvailableVersion);
        Assert.False(string.IsNullOrWhiteSpace(mmFail.CheckErrorMessage));
    }

    [Fact]
    public async Task PluginVerification_OverwritesUpToDateOnFailure_AndInvalidatesOnBaseOrVersionChange()
    {
        var instA = PrepareFakeBaseWithFrameworks(rootA);
        var instB = PrepareFakeBaseWithFrameworks(rootB);

        string pluginDirA = Path.Combine(instA.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "plugins", "TestPlugin");
        Directory.CreateDirectory(pluginDirA);
        File.WriteAllBytes(Path.Combine(pluginDirA, "TestPlugin.dll"), [1, 2, 3, 4]);

        var meta = new[]
        {
            new
            {
                Id = "css:testplugin",
                Name = "TestPlugin",
                Framework = "CounterStrikeSharp",
                Version = "1.0.0",
                Author = "Tester",
                Description = "Desc",
                Dependencies = Array.Empty<string>(),
                SourceKind = PluginSourceKind.GitHubRelease,
                SourceReference = "acme/test-plugin@1.0.0",
                GitHubRepository = "acme/test-plugin",
                InstalledRelease = "1.0.0"
            }
        };
        File.WriteAllText(Path.Combine(instA.Root, "plugins-metadata.json"), JsonSerializer.Serialize(meta));

        bool fail = false;
        var handler = new StubHttpHandler(req =>
        {
            if (fail) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            string url = req.RequestUri?.ToString() ?? "";
            if (url.EndsWith("/repos/acme/test-plugin", StringComparison.OrdinalIgnoreCase))
                return JsonOk("""{"name":"test-plugin","owner":{"login":"acme"},"description":"Desc","html_url":"https://github.com/acme/test-plugin"}""");
            if (url.Contains("/repos/acme/test-plugin/releases", StringComparison.OrdinalIgnoreCase))
                return JsonOk("""
                [{"tag_name":"v1.0.0","draft":false,"prerelease":false,"assets":[{"name":"TestPlugin-1.0.0.zip","browser_download_url":"https://github.com/acme/test-plugin/releases/download/v1.0.0/TestPlugin-1.0.0.zip"}]}]
                """);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var svc = new PluginManagerService(new HttpClient(handler));
        var fwA = await new FrameworkManagerService(new HttpClient(handler)).InspectAsync(instA);
        var plugin = (await svc.ScanPluginsAsync(instA, fwA)).Single();

        // Successful check persists UpToDate
        var checkedOk = await svc.CheckPluginUpdateAsync(instA, plugin, fwA);
        Assert.Equal(ExtensionCheckOutcome.UpToDate, checkedOk.CheckOutcome);
        Assert.NotNull(checkedOk.LastCheckedUtc);

        // Failed check on a fresh HTTP inspector MUST throw or return Failed AND persist Failed (overwriting UpToDate)!
        fail = true;
        var svcFail = new PluginManagerService(new HttpClient(handler));
        try
        {
            var failedResult = await svcFail.CheckPluginUpdateAsync(instA, checkedOk, fwA);
            Assert.Equal(ExtensionCheckOutcome.Failed, failedResult.CheckOutcome);
        }
        catch (Exception)
        {
            // Throwing on HTTP/IO failure is also valid as long as Failed was persisted.
        }
        var svcReload = new PluginManagerService(new HttpClient(handler));
        var afterFail = (await svcReload.ScanPluginsAsync(instA, fwA)).Single();
        Assert.Equal(ExtensionCheckOutcome.Failed, afterFail.CheckOutcome);
        Assert.Null(afterFail.LatestAvailableVersion);
        Assert.False(string.IsNullOrWhiteSpace(afterFail.CheckErrorMessage));

        // Copying plugins-metadata.json to Base B must NOT reuse Base A's check result
        string pluginDirB = Path.Combine(instB.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "plugins", "TestPlugin");
        Directory.CreateDirectory(pluginDirB);
        File.WriteAllBytes(Path.Combine(pluginDirB, "TestPlugin.dll"), [1, 2, 3, 4]);
        File.Copy(Path.Combine(instA.Root, "plugins-metadata.json"), Path.Combine(instB.Root, "plugins-metadata.json"), overwrite: true);
        var onB = (await svcReload.ScanPluginsAsync(instB, fwA)).Single();
        Assert.Equal(ExtensionCheckOutcome.NotChecked, onB.CheckOutcome);
        Assert.Null(onB.LastCheckedUtc);
    }
}
