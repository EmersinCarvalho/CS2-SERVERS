using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class Stage161PluginImportTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "ext161-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    private Installation PrepareReadyInstallation()
    {
        var install = new Installation(root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        string csgo = Path.Combine(install.BaseDirectory, "game", "csgo");
        Directory.CreateDirectory(Path.Combine(csgo, "addons", "metamod", "bin", "win64"));
        Directory.CreateDirectory(Path.Combine(csgo, "addons", "counterstrikesharp", "bin", "win64"));
        File.WriteAllText(Path.Combine(csgo, "gameinfo.gi"), "\"GameInfo\" { SearchPaths { Game csgo/addons/metamod\n Game csgo } }");
        File.WriteAllText(Path.Combine(csgo, "addons", "metamod", "bin", "win64", "metamod.2.cs2.dll"), "mm");
        File.WriteAllText(Path.Combine(csgo, "addons", "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll"), "css");
        return install;
    }

    private static byte[] CreateZipBytes(params (string Entry, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (entryName, content) in entries)
            {
                var entry = zip.CreateEntry(entryName);
                using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                sw.Write(content);
            }
        }
        return ms.ToArray();
    }

    [Theory]
    [InlineData("https://github.com/ianlucas/cs2-css-inventory-simulator.git", PluginInputKind.GitHubRepository, "ianlucas/cs2-css-inventory-simulator", null, null)]
    [InlineData("https://github.com/abnerfs/cs2-rockthevote", PluginInputKind.GitHubRepository, "abnerfs/cs2-rockthevote", null, null)]
    [InlineData("https://github.com/abnerfs/cs2-rockthevote/releases", PluginInputKind.GitHubRepository, "abnerfs/cs2-rockthevote", null, null)]
    [InlineData("https://github.com/abnerfs/cs2-rockthevote/releases/latest", PluginInputKind.GitHubRepository, "abnerfs/cs2-rockthevote", null, null)]
    [InlineData("https://github.com/abnerfs/cs2-rockthevote/releases/tag/v1.8.5", PluginInputKind.GitHubReleaseTag, "abnerfs/cs2-rockthevote", "v1.8.5", null)]
    [InlineData("https://github.com/ianlucas/cs2-css-inventory-simulator/releases/download/3.8.4/InventorySimulator-v3.8.4.zip", PluginInputKind.GitHubAssetZip, "ianlucas/cs2-css-inventory-simulator", "3.8.4", "InventorySimulator-v3.8.4.zip")]
    [InlineData("https://release-assets.githubusercontent.com/files/plugin.zip", PluginInputKind.DirectAssetZip, null, null, "plugin.zip")]
    [InlineData("abnerfs/cs2-rockthevote", PluginInputKind.GitHubRepository, "abnerfs/cs2-rockthevote", null, null)]
    public void SourceResolver_NormalizesAllSupportedFormats(
        string raw,
        PluginInputKind expectedKind,
        string? expectedRepo,
        string? expectedTag,
        string? expectedAsset)
    {
        var parsed = PluginSourceResolver.Parse(raw);
        Assert.True(parsed.IsValid);
        Assert.Equal(expectedKind, parsed.InputKind);
        Assert.Equal(expectedRepo, parsed.GitHubRepository);
        Assert.Equal(expectedTag, parsed.ReleaseTag);
        Assert.Equal(expectedAsset, parsed.AssetName);
    }

    [Fact]
    public void SourceResolver_RejectsUnsafeInputsAndAcceptsLocalZip()
    {
        Assert.False(PluginSourceResolver.Parse("http://github.com/a/b").IsValid);
        Assert.False(PluginSourceResolver.Parse("https://untrusted.example.com/plugin.zip").IsValid);
        Assert.False(PluginSourceResolver.Parse("not a repo").IsValid);
        Assert.False(PluginSourceResolver.Parse(@"\\server\share\plugin.zip").IsValid);

        string localZip = Path.Combine(root, "sample.zip");
        var local = PluginSourceResolver.Parse(localZip);
        Assert.True(local.IsValid);
        Assert.Equal(PluginInputKind.LocalZip, local.InputKind);
        Assert.Equal(Path.GetFullPath(localZip), local.LocalFilePath);
    }

    [Fact]
    public async Task Inspector_IdentifiesWebAppAndSuggestsCompiledPluginRepository()
    {
        var http = new HttpClient(new RoutingHandler(req =>
        {
            string url = req.RequestUri!.AbsolutePath;
            if (url == "/repos/ianlucas/cs2-inventory-simulator")
            {
                return JsonResp("""{"name":"cs2-inventory-simulator","owner":{"login":"ianlucas"},"description":"A web-based Counter-Strike 2 inventory simulator","html_url":"https://github.com/ianlucas/cs2-inventory-simulator","language":"TypeScript","topics":["counter-strike-2","react","remix","prisma"]}""");
            }
            if (url == "/repos/ianlucas/cs2-inventory-simulator/releases")
            {
                return JsonResp("""[{"tag_name":"v2.53.0","prerelease":false,"draft":false,"assets":[]}]""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var inspector = new GitHubPluginInspector(http);
        var result = await inspector.InspectAsync("https://github.com/ianlucas/cs2-inventory-simulator.git");

        Assert.False(result.IsCompatible);
        Assert.Equal(PluginCompatibilityStatus.IncompatibleWebApp, result.CompatibilityStatus);
        Assert.NotNull(result.CompanionSuggestion);
        Assert.Equal("ianlucas/cs2-css-inventory-simulator", result.CompanionSuggestion!.Repository);
        Assert.Equal("https://github.com/ianlucas/cs2-css-inventory-simulator.git", result.CompanionSuggestion.OfficialUrl);
        Assert.Contains("aplicação web", result.CompatibilityReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Inspector_SkipsPrereleasesByDefaultAndUsesETagCacheAndHandlesRateLimits()
    {
        int calls = 0;
        bool rateLimited = false;

        byte[] zipV1 = CreateZipBytes(("MyPlugin/MyPlugin.dll", "dll-1"));
        string sha1 = Convert.ToHexStringLower(SHA256.HashData(zipV1));

        var http = new HttpClient(new RoutingHandler(req =>
        {
            calls++;
            if (rateLimited)
            {
                var rl = new HttpResponseMessage(HttpStatusCode.Forbidden);
                rl.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
                rl.Headers.TryAddWithoutValidation("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString());
                return rl;
            }

            string path = req.RequestUri!.AbsolutePath;
            if (req.Headers.IfNoneMatch.Any(e => e.Tag == "\"etag-1\""))
                return new HttpResponseMessage(HttpStatusCode.NotModified);

            if (path == "/repos/author/my-plugin")
                return JsonResp("""{"name":"my-plugin","owner":{"login":"author"},"description":"Demo plugin","html_url":"https://github.com/author/my-plugin","language":"C#","topics":["cs2"]}""", "\"etag-1\"");

            if (path == "/repos/author/my-plugin/releases")
            {
                return JsonResp($$"""
                [
                  {"tag_name":"v2.0.0-beta.1","prerelease":true,"draft":false,"published_at":"2026-12-10T10:00:00Z","assets":[{"name":"MyPlugin-2.0.0-beta.1.zip","browser_download_url":"https://github.com/author/my-plugin/releases/download/v2.0.0-beta.1/MyPlugin-2.0.0-beta.1.zip","size":123,"digest":"sha256:{{sha1}}"}]},
                  {"tag_name":"v1.5.0","prerelease":false,"draft":false,"published_at":"2026-12-01T10:00:00Z","assets":[{"name":"MyPlugin-v1.5.0.zip","browser_download_url":"https://github.com/author/my-plugin/releases/download/v1.5.0/MyPlugin-v1.5.0.zip","size":120,"digest":"sha256:{{sha1}}"}]}
                ]
                """, "\"etag-1\"");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var inspector = new GitHubPluginInspector(http);
        var stableOnly = await inspector.InspectAsync("author/my-plugin", includePrereleases: false);
        Assert.True(stableOnly.IsCompatible);
        Assert.Equal("1.5.0", stableOnly.SelectedRelease!.NormalizedVersion);
        Assert.False(stableOnly.FromHttpCache);

        // Repeat query triggers 304 Not Modified cache hit
        var cachedCall = await inspector.InspectAsync("author/my-plugin", includePrereleases: false);
        Assert.True(cachedCall.FromHttpCache);
        Assert.Equal("1.5.0", cachedCall.SelectedRelease!.NormalizedVersion);

        // Opt-in prerelease picks v2.0.0-beta.1
        inspector.ClearCache();
        var withPre = await inspector.InspectAsync("author/my-plugin", includePrereleases: true);
        Assert.True(withPre.IsCompatible);
        Assert.Equal("2.0.0-beta.1", withPre.SelectedRelease!.NormalizedVersion);

        // Rate limit handling
        inspector.ClearCache();
        rateLimited = true;
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => inspector.InspectAsync("author/my-plugin"));
        Assert.Contains("Limite de pedidos da API do GitHub", ex.Message);
    }

    [Fact]
    public void PackageValidator_RejectsScriptsAndSourceZipsAndLocatesGameDataAndRockTheVote()
    {
        // 1. Dangerous .ps1 inside ZIP rejected
        string badScriptDir = Path.Combine(root, "s1");
        Directory.CreateDirectory(Path.Combine(badScriptDir, "Evil"));
        File.WriteAllText(Path.Combine(badScriptDir, "Evil", "Evil.dll"), "x");
        File.WriteAllText(Path.Combine(badScriptDir, "Evil", "setup.ps1"), "Remove-Item");
        Assert.Throws<InvalidDataException>(() => PluginPackageValidator.ValidateAndLocatePayload(badScriptDir));

        // 2. Source-only repo zip rejected
        string srcOnlyDir = Path.Combine(root, "s2");
        Directory.CreateDirectory(srcOnlyDir);
        File.WriteAllText(Path.Combine(srcOnlyDir, "package.json"), "{}");
        File.WriteAllText(Path.Combine(srcOnlyDir, "Plugin.cs"), "class X {}");
        var srcEx = Assert.Throws<InvalidDataException>(() => PluginPackageValidator.ValidateAndLocatePayload(srcOnlyDir));
        Assert.Contains("código-fonte", srcEx.Message, StringComparison.OrdinalIgnoreCase);

        // 3. InventorySimulator real layout: addons/counterstrikesharp/plugins/... + gamedata
        string invDir = Path.Combine(root, "s3");
        Directory.CreateDirectory(Path.Combine(invDir, "addons", "counterstrikesharp", "plugins", "InventorySimulator"));
        Directory.CreateDirectory(Path.Combine(invDir, "addons", "counterstrikesharp", "gamedata"));
        File.WriteAllText(Path.Combine(invDir, "addons", "counterstrikesharp", "plugins", "InventorySimulator", "InventorySimulator.dll"), "dll");
        File.WriteAllText(Path.Combine(invDir, "addons", "counterstrikesharp", "plugins", "InventorySimulator", "InventorySimulator.deps.json"),
            """{"libraries":{"CounterStrikeSharp.API/1.0.300":{"type":"package"}}}""");
        File.WriteAllText(Path.Combine(invDir, "addons", "counterstrikesharp", "gamedata", "inventory-simulator.json"), "{}");

        var invPayload = PluginPackageValidator.ValidateAndLocatePayload(invDir);
        Assert.Equal("InventorySimulator", invPayload.PluginName);
        Assert.NotNull(invPayload.GameDataSourceDirectory);
        Assert.Equal("1.0.300", invPayload.RequiredCssApiVersion);
        Assert.Contains("CounterStrikeSharp.API (1.0.300)", invPayload.Dependencies);

        // 4. RockTheVote real layout: RockTheVote/RockTheVote.dll at root
        string rtvDir = Path.Combine(root, "s4");
        Directory.CreateDirectory(Path.Combine(rtvDir, "RockTheVote"));
        File.WriteAllText(Path.Combine(rtvDir, "RockTheVote", "RockTheVote.dll"), "dll");
        var rtvPayload = PluginPackageValidator.ValidateAndLocatePayload(rtvDir);
        Assert.Equal("RockTheVote", rtvPayload.PluginName);
    }

    [Fact]
    public async Task PluginManager_FullLifecycle_MigratesLegacyHashVersion_PreservesConfigs_UpdatesAndRestores()
    {
        var install = PrepareReadyInstallation();

        // Seed legacy plugins-metadata.json with long +hash Version like real lab InventorySimulator
        Directory.CreateDirectory(Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "plugins", "InventorySimulator"));
        await File.WriteAllTextAsync(Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "plugins", "InventorySimulator", "InventorySimulator.dll"), "v383");
        await File.WriteAllTextAsync(Path.Combine(install.Root, "plugins-metadata.json"), """
        [
          {
            "Id": "css:inventorysimulator",
            "Name": "InventorySimulator",
            "Framework": "CounterStrikeSharp",
            "Version": "1.0.0+0fa7549f2bb84c9bc07d0762eb2e23c2f8425df6",
            "Author": "ianlucas",
            "Description": "CS2 Inventory Simulator plugin",
            "Dependencies": ["CounterStrikeSharp", "Metamod:Source"],
            "SourceKind": 2,
            "SourceReference": "ianlucas/cs2-css-inventory-simulator@3.8.3 (InventorySimulator-v3.8.3.zip)"
          }
        ]
        """);

        byte[] invV384Zip = CreateZipBytes(
            ("addons/counterstrikesharp/plugins/InventorySimulator/InventorySimulator.dll", "v384-dll"),
            ("addons/counterstrikesharp/gamedata/inventory-simulator.json", "{\"sig\":true}"),
            ("addons/counterstrikesharp/configs/plugins/InventorySimulator/InventorySimulator.json", "{\"default\":true}"));
        string invV384Sha = Convert.ToHexStringLower(SHA256.HashData(invV384Zip));

        // Seed user's customized config beforehand to ensure update preserves it!
        string customCfgPath = Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "configs", "plugins", "InventorySimulator", "InventorySimulator.json");
        Directory.CreateDirectory(Path.GetDirectoryName(customCfgPath)!);
        await File.WriteAllTextAsync(customCfgPath, "{\"customized\":true}");

        var http = new HttpClient(new RoutingHandler(req =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/repos/ianlucas/cs2-css-inventory-simulator")
                return JsonResp("""{"name":"cs2-css-inventory-simulator","owner":{"login":"ianlucas"},"description":"CSS plugin","html_url":"https://github.com/ianlucas/cs2-css-inventory-simulator","language":"C#"}""");
            if (p == "/repos/ianlucas/cs2-css-inventory-simulator/releases")
                return JsonResp($$"""[{"tag_name":"3.8.4","prerelease":false,"draft":false,"published_at":"2026-12-07T19:12:25Z","assets":[{"name":"InventorySimulator-v3.8.4.zip","browser_download_url":"https://github.com/ianlucas/cs2-css-inventory-simulator/releases/download/3.8.4/InventorySimulator-v3.8.4.zip","size":{{invV384Zip.Length}},"digest":"sha256:{{invV384Sha}}"}]}]""");
            if (p.EndsWith("InventorySimulator-v3.8.4.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(invV384Zip) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var fwMgr = new FrameworkManagerService(http);
        var fwStatuses = await fwMgr.InspectAsync(install);
        var depsReport = PluginManagerService.EvaluateDependencies(fwStatuses);
        Assert.True(depsReport.AllSatisfied);

        var pm = new PluginManagerService(http);

        // Verify legacy metadata migration: main version is 3.8.3 (not +0fa7549...) while internal DLL version retains 1.0.0+0fa7549...
        var initial = Assert.Single(await pm.ScanPluginsAsync(install, fwStatuses));
        Assert.Equal("3.8.3", initial.DisplayVersion);
        Assert.Equal("1.0.0+0fa7549f2bb84c9bc07d0762eb2e23c2f8425df6", initial.InternalDllVersion);
        Assert.Equal("ianlucas/cs2-css-inventory-simulator", initial.GitHubRepository);
        Assert.Equal(PluginOperationalState.Installed, initial.OperationalState);

        // Check update finds 3.8.4
        var checkedPlugin = await pm.CheckPluginUpdateAsync(install, initial, fwStatuses);
        Assert.Equal("3.8.4", checkedPlugin.LatestAvailableVersion);
        Assert.True(checkedPlugin.HasUpdateAvailable);
        Assert.Equal(PluginOperationalState.UpdateAvailable, checkedPlugin.OperationalState);

        // Execute update -> writes 3.8.4 + gamedata, preserves custom config, stores SHA-256 & 3.8.3 backup snapshot
        var updatedPlugin = await pm.UpdatePluginAsync(install, checkedPlugin, fwStatuses);
        Assert.Equal("3.8.4", updatedPlugin.DisplayVersion);
        Assert.Equal(invV384Sha, updatedPlugin.PackageSha256);
        Assert.False(updatedPlugin.HasUpdateAvailable);
        Assert.Equal(PluginOperationalState.UpToDate, updatedPlugin.OperationalState);
        var mergedCfg = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(customCfgPath))!.AsObject();
        Assert.True(mergedCfg["customized"]?.GetValue<bool>());
        Assert.True(mergedCfg["default"]?.GetValue<bool>());
        Assert.True(File.Exists(Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "gamedata", "inventory-simulator.json")));
        var prevSnap = Assert.Single(updatedPlugin.VersionHistory!);
        Assert.Equal("3.8.3", prevSnap.ReleaseVersion);

        // Restore back to 3.8.3 from recorded backup
        var restored = await pm.RestorePreviousVersionAsync(install, updatedPlugin, prevSnap, fwStatuses);
        Assert.Equal("3.8.3", restored.DisplayVersion);
        Assert.Equal("v383", await File.ReadAllTextAsync(Path.Combine(restored.DirectoryPath, "InventorySimulator.dll")));

        // Manual repository association & policy settings for local plugin without guessing
        await pm.SetPluginUpdateSettingsAsync(install, restored, PluginUpdatePolicy.Automatic, true);
        var withPolicy = Assert.Single(await pm.ScanPluginsAsync(install, fwStatuses));
        Assert.Equal(PluginUpdatePolicy.Automatic, withPolicy.UpdatePolicy);
        Assert.True(withPolicy.IncludePrereleases);

        var reAssociated = await pm.AssociateRepositoryAsync(install, withPolicy, "https://github.com/ianlucas/cs2-css-inventory-simulator.git", fwStatuses);
        Assert.Equal("ianlucas/cs2-css-inventory-simulator", reAssociated.GitHubRepository);
    }

    [Fact]
    public void OperationalState_MapsAllTenRequiredStatesDistinctly()
    {
        var basePlugin = new InstalledPluginInfo(
            "css:demo", "Demo", "CounterStrikeSharp", "1.0.0", "Author", "Desc",
            ["Metamod:Source"], PluginSourceKind.LocalZip, "demo.zip", true, root, false, null,
            PluginServerLoadState.Unknown, "Desc");

        Assert.Equal(PluginOperationalState.Installed, basePlugin.OperationalState);
        Assert.Equal(PluginOperationalState.Loaded, (basePlugin with { ServerLoadState = PluginServerLoadState.ConfirmedLoaded }).OperationalState);
        Assert.Equal(PluginOperationalState.Disabled, (basePlugin with { IsEnabled = false }).OperationalState);
        Assert.Equal(PluginOperationalState.UpToDate, (basePlugin with { LatestAvailableVersion = "1.0.0", LastCheckedUtc = DateTimeOffset.UtcNow }).OperationalState);
        Assert.Equal(PluginOperationalState.UpdateAvailable, (basePlugin with { LatestAvailableVersion = "2.0.0", LastCheckedUtc = DateTimeOffset.UtcNow }).OperationalState);
        Assert.Equal(PluginOperationalState.AwaitingMaintenance, (basePlugin with { AwaitingMaintenance = true }).OperationalState);
        Assert.Equal(PluginOperationalState.MissingDependency, (basePlugin with { HasMissingDependency = true }).OperationalState);
        Assert.Equal(PluginOperationalState.Incompatible, (basePlugin with { IsIncompatible = true }).OperationalState);
        Assert.Equal(PluginOperationalState.LoadFailed, (basePlugin with { ServerLoadState = PluginServerLoadState.FailedToLoad }).OperationalState);
        Assert.Equal(PluginOperationalState.Unknown, (basePlugin with { Version = "Desconhecida", SourceKind = PluginSourceKind.SharedBase }).OperationalState);
    }

    private static HttpResponseMessage JsonResp(string json, string? etag = null)
    {
        var msg = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (etag is not null)
            msg.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return msg;
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
