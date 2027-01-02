using System.IO.Compression;
using System.Text;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class PluginRecognitionRegressionTests : IDisposable
{
    private readonly string root;
    private readonly Installation installation;
    private readonly FrameworkStatus[] readyFrameworks;

    public PluginRecognitionRegressionTests()
    {
        root = Path.Combine(Path.GetTempPath(), "cs2-plugin-reg-" + Guid.NewGuid().ToString("N"));
        string installRoot = Path.Combine(root, "install");
        installation = new Installation(installRoot);
        installation.PrepareRoot();

        string sharedCss = InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory);
        Directory.CreateDirectory(Path.Combine(sharedCss, "bin", "win64"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "api"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "dotnet"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "configs", "plugins"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "plugins"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "gamedata"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "shared"));

        File.WriteAllBytes(Path.Combine(sharedCss, "bin", "win64", "counterstrikesharp.dll"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(sharedCss, "configs", "core.json"), "{}");

        string csgoDir = Path.Combine(installation.BaseDirectory, "game", "csgo");
        Directory.CreateDirectory(csgoDir);
        File.WriteAllText(Path.Combine(csgoDir, "gameinfo.gi"), "SearchPaths { Game csgo/addons/metamod }");

        readyFrameworks =
        [
            new FrameworkStatus(FrameworkKind.MetamodSource, "Metamod:Source", "https://github.com/alliedmodders/metamod-source", "alliedmodders/metamod-source", true, "2.0.0", "2.0.0", 18, 18, [], true, false, "OK", Path.Combine(csgoDir, "addons", "metamod")),
            new FrameworkStatus(FrameworkKind.CounterStrikeSharp, "CounterStrikeSharp", "https://github.com/roflmuffin/CounterStrikeSharp", "roflmuffin/CounterStrikeSharp", true, "v1.0.381", "v1.0.381", 18, 18, ["Metamod:Source"], true, false, "OK", sharedCss)
        ];
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
                DirectoryJunctionHelper.SafeDeleteDirectoryPreservingJunctionTargets(root);
        }
        catch { }
    }

    private string WritePluginZip(string pluginName, string version, string? configJson = null)
    {
        string path = Path.Combine(root, $"{pluginName}-{version}-{Guid.NewGuid():N}.zip");
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);

        using (var s = zip.CreateEntry($"addons/counterstrikesharp/plugins/{pluginName}/{pluginName}.dll").Open())
            s.Write(Encoding.UTF8.GetBytes($"FAKE-DLL-{pluginName}-{version}"));

        using (var s = zip.CreateEntry($"addons/counterstrikesharp/plugins/{pluginName}/plugin.json").Open())
            s.Write(Encoding.UTF8.GetBytes($"{{\"version\":\"{version}\",\"author\":\"Dev\",\"description\":\"Plugin {pluginName}\"}}"));

        if (configJson is not null)
        {
            using var s = zip.CreateEntry($"addons/counterstrikesharp/configs/plugins/{pluginName}/{pluginName}.json").Open();
            s.Write(Encoding.UTF8.GetBytes(configJson));
        }

        return path;
    }

    [Fact]
    public async Task LegacyGlobalAndPerInstance_MatchMaterializedRuntimeAndConfigs_WithoutSilentMigration()
    {
        var svc = new PluginManagerService();
        var cfgSvc = new PluginConfigService();

        // Seed LegacyShared plugin directly on disk (no metadata entry)
        string sharedCss = InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory);
        string legacyDir = Path.Combine(sharedCss, "plugins", "LegacyMod");
        string legacyCfgDir = Path.Combine(sharedCss, "configs", "plugins", "LegacyMod");
        Directory.CreateDirectory(legacyDir);
        Directory.CreateDirectory(legacyCfgDir);
        File.WriteAllBytes(Path.Combine(legacyDir, "LegacyMod.dll"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(legacyCfgDir, "LegacyMod.json"), "{\"legacy\":true}");

        await svc.ImportFromZipForScopeAsync(installation, WritePluginZip("GlobalMod", "1.0.0", "{\"g\":1}"), PluginScopeSelection.Global);
        await svc.ImportFromZipForScopeAsync(installation, WritePluginZip("OnlyA", "1.0.0", "{\"a\":1}"), PluginScopeSelection.ForInstances(["srv-a"]));
        await svc.ImportFromZipForScopeAsync(installation, WritePluginZip("OnlyB", "2.0.0", "{\"b\":2}"), PluginScopeSelection.ForInstances(["srv-b"]));

        var all = await svc.ScanPluginsAsync(installation, readyFrameworks);
        Assert.Equal(PluginScopeKind.LegacyShared, all.Single(p => p.Name == "LegacyMod").Scope);
        Assert.Equal(PluginScopeKind.Global, all.Single(p => p.Name == "GlobalMod").Scope);
        Assert.Equal(PluginScopeKind.PerInstance, all.Single(p => p.Name == "OnlyA").Scope);
        Assert.Equal(PluginScopeKind.PerInstance, all.Single(p => p.Name == "OnlyB").Scope);

        // Materialize both instances
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-b");

        var matA = InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-a");
        var matB = InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-b");

        var uiA = all.Where(p => p.AppliesToInstance("srv-a")).Select(p => p.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        var uiB = all.Where(p => p.AppliesToInstance("srv-b")).Select(p => p.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

        Assert.Equal(uiA, matA);
        Assert.Equal(uiB, matB);
        Assert.Equal(["GlobalMod", "LegacyMod", "OnlyA"], matA);
        Assert.Equal(["GlobalMod", "LegacyMod", "OnlyB"], matB);

        // Independent configs
        Assert.Single(cfgSvc.DiscoverConfigs(installation, "OnlyA", PluginScopeKind.PerInstance, "srv-a"));
        Assert.Empty(cfgSvc.DiscoverConfigs(installation, "OnlyA", PluginScopeKind.PerInstance, "srv-b"));
        Assert.Single(cfgSvc.DiscoverConfigs(installation, "OnlyB", PluginScopeKind.PerInstance, "srv-b"));
        Assert.Empty(cfgSvc.DiscoverConfigs(installation, "OnlyB", PluginScopeKind.PerInstance, "srv-a"));
    }

    [Fact]
    public void MaterializeForInstance_CreatesConfigJunctionAndRescuesRuntimeCreatedConfigs()
    {
        // Plugin with NO config folder before first launch
        string pluginDir = Path.Combine(InstancePluginRuntimeMaterializer.GetInstancePluginsDirectory(installation.Root, "srv-a"), "NewMod");
        Directory.CreateDirectory(pluginDir);
        File.WriteAllBytes(Path.Combine(pluginDir, "NewMod.dll"), [7, 8, 9]);

        // 1) Simulate a real (non-junction) runtime config created by CSS on an earlier version
        string runtimeCfgDir = Path.Combine(InstancePluginRuntimeMaterializer.GetInstanceRuntimeRoot(installation.BaseDirectory, "srv-a"), "configs", "plugins", "NewMod");
        Directory.CreateDirectory(runtimeCfgDir);
        File.WriteAllText(Path.Combine(runtimeCfgDir, "NewMod.json"), "{\"createdAtRuntime\":true}");

        // 2) Re-materialize -> must rescue config into canonical store AND create NTFS junction
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");

        string canonicalCfgFile = Path.Combine(InstancePluginRuntimeMaterializer.GetInstanceConfigsDirectory(installation.Root, "srv-a"), "NewMod", "NewMod.json");
        Assert.True(File.Exists(canonicalCfgFile));
        Assert.Contains("createdAtRuntime", File.ReadAllText(canonicalCfgFile));
        Assert.True(DirectoryJunctionHelper.IsReparsePoint(runtimeCfgDir));

        // 3) Plugin writes an updated config through the runtime junction -> persists across restart and never contaminates srv-b
        File.WriteAllText(Path.Combine(runtimeCfgDir, "NewMod.json"), "{\"updated\":42}");
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");
        Assert.Contains("\"updated\":42", File.ReadAllText(canonicalCfgFile));

        var cfgSvc = new PluginConfigService();
        Assert.Single(cfgSvc.DiscoverConfigs(installation, "NewMod", PluginScopeKind.PerInstance, "srv-a"));
        Assert.Empty(cfgSvc.DiscoverConfigs(installation, "NewMod", PluginScopeKind.PerInstance, "srv-b"));
    }

    [Fact]
    public async Task ScanPluginsAsync_ToleratesMissingCorruptDuplicateMalformedAndInconsistentMetadata()
    {
        string sharedCss = InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory);
        string sharedPlugin = Path.Combine(sharedCss, "plugins", "SharedMod");
        Directory.CreateDirectory(sharedPlugin);
        File.WriteAllBytes(Path.Combine(sharedPlugin, "SharedMod.dll"), [1, 2, 3]);

        string instPlugin = Path.Combine(InstancePluginRuntimeMaterializer.GetInstancePluginsDirectory(installation.Root, "srv-a"), "InstMod");
        Directory.CreateDirectory(instPlugin);
        File.WriteAllBytes(Path.Combine(instPlugin, "InstMod.dll"), [4, 5, 6]);

        var svc = new PluginManagerService();
        string metaPath = Path.Combine(installation.Root, "plugins-metadata.json");

        // A) Missing metadata file
        if (File.Exists(metaPath)) File.Delete(metaPath);
        var scanMissing = await svc.ScanPluginsAsync(installation, readyFrameworks);
        Assert.Equal(PluginScopeKind.LegacyShared, scanMissing.Single(p => p.Name == "SharedMod").Scope);
        Assert.Equal(PluginScopeKind.PerInstance, scanMissing.Single(p => p.Name == "InstMod").Scope);

        // B) Corrupt JSON metadata file
        File.WriteAllText(metaPath, "{ not valid json !!!");
        var scanCorrupt = await svc.ScanPluginsAsync(installation, readyFrameworks);
        Assert.Equal(PluginScopeKind.LegacyShared, scanCorrupt.Single(p => p.Name == "SharedMod").Scope);
        Assert.Equal(PluginScopeKind.PerInstance, scanCorrupt.Single(p => p.Name == "InstMod").Scope);

        // C) Duplicate IDs, malformed CheckedBaseRoot, and inconsistent PerInstance scope on shared folder
        File.WriteAllText(metaPath, """
            [
              {
                "Id": "css:sharedmod",
                "Name": "SharedMod",
                "Framework": "CounterStrikeSharp",
                "Version": "1.0.0",
                "Author": "A",
                "Description": "First",
                "Dependencies": [],
                "SourceKind": 1,
                "Scope": 2,
                "CheckedBaseRoot": "Z:\\bad<>path\u0001"
              },
              {
                "Id": "css:sharedmod",
                "Name": "SharedMod",
                "Framework": "CounterStrikeSharp",
                "Version": "1.1.0",
                "Author": "B",
                "Description": "Second",
                "Dependencies": [],
                "SourceKind": 1,
                "Scope": 2,
                "CheckedBaseRoot": "Z:\\bad<>path\u0001"
              }
            ]
            """);

        var scanEdge = await svc.ScanPluginsAsync(installation, readyFrameworks);
        var sharedFound = scanEdge.Single(p => p.Name == "SharedMod");
        Assert.Equal(PluginScopeKind.LegacyShared, sharedFound.Scope);
        Assert.True(sharedFound.AppliesToInstance("srv-a"));
        Assert.True(sharedFound.AppliesToInstance("srv-b"));
        Assert.Equal("1.1.0", sharedFound.DisplayVersion);
        Assert.Equal(ExtensionCheckOutcome.NotChecked, sharedFound.CheckOutcome);
        Assert.Contains(scanEdge, p => p.Name == "InstMod");
    }

    [Fact]
    public async Task BrokenJunction_IsSkippedDuringScanAndMaterialize_ReportedByInspectHealth_AndRepairedSafely()
    {
        var svc = new PluginManagerService();
        await svc.ImportFromZipForScopeAsync(installation, WritePluginZip("HealthyMod", "1.0.0", "{\"ok\":true}"), PluginScopeSelection.ForInstances(["srv-a"]));

        // Create a dangling junction inside srv-a plugins-store/plugins
        string goneTarget = Path.Combine(root, "deleted-plugin-target");
        Directory.CreateDirectory(goneTarget);
        File.WriteAllText(Path.Combine(goneTarget, "Gone.dll"), "x");
        string brokenLink = Path.Combine(InstancePluginRuntimeMaterializer.GetInstancePluginsDirectory(installation.Root, "srv-a"), "BrokenMod");
        DirectoryJunctionHelper.CreateJunction(brokenLink, goneTarget);
        Directory.Delete(goneTarget, recursive: true);

        Assert.True(DirectoryJunctionHelper.IsReparsePoint(brokenLink));
        Assert.True(DirectoryJunctionHelper.IsBrokenJunction(brokenLink));

        // Scan and materialize must NOT fail and must still recognize HealthyMod
        var scanned = await svc.ScanPluginsAsync(installation, readyFrameworks);
        Assert.Single(scanned, p => p.Name == "HealthyMod");
        Assert.DoesNotContain(scanned, p => p.Name == "BrokenMod");

        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");
        Assert.Equal(["HealthyMod"], InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-a"));

        // InspectHealth must detect the broken junction and flag auto-repair
        var report = InstancePluginRuntimeMaterializer.InspectHealth(installation, ["srv-a"]);
        Assert.False(report.IsHealthy);
        Assert.True(report.CanAutoRepair);
        Assert.Contains(report.Issues, i => i.Kind == PluginLayoutIssueKind.BrokenJunction && i.Path.Equals(brokenLink, StringComparison.OrdinalIgnoreCase));

        // RepairRuntimeJunctions removes only the broken junction and keeps HealthyMod + configs untouched
        var repaired = InstancePluginRuntimeMaterializer.RepairRuntimeJunctions(installation, ["srv-a"]);
        Assert.True(repaired.RemovedBrokenJunctions >= 1);
        Assert.Equal(1, repaired.RematerializedInstances);
        Assert.False(DirectoryJunctionHelper.IsReparsePoint(brokenLink));

        string healthyCfg = Path.Combine(InstancePluginRuntimeMaterializer.GetInstanceConfigsDirectory(installation.Root, "srv-a"), "HealthyMod", "HealthyMod.json");
        Assert.True(File.Exists(healthyCfg));
        Assert.Contains("\"ok\":true", File.ReadAllText(healthyCfg));

        var afterReport = InstancePluginRuntimeMaterializer.InspectHealth(installation, ["srv-a"]);
        Assert.True(afterReport.IsHealthy);
    }

    [Fact]
    public async Task ReloadSnapshotFromDiskAsync_LoadsWorkerWrittenUpdatesReadOnly()
    {
        var store = new PluginUpdateStore();
        var doc = new PluginUpdateStoreDocument(
            PluginUpdateStore.CurrentSchemaVersion,
            new PluginAutoUpdateSettings(CheckIntervalMinutes: 30, OnlyUpdateWhenEmptyOrStopped: true, LastCheckSummary: "Worker OK"),
            [],
            [],
            []);
        await store.SaveAsync(installation.Root, doc);

        var lifecycle = new InstanceLifecycleManager(() => installation);
        var autoRecovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => false);
        var fwSvc = new FrameworkManagerService();
        var plSvc = new PluginManagerService();
        await using var autoUpd = new PluginAutoUpdateService(() => installation, () => [], lifecycle, autoRecovery, null, fwSvc, plSvc, store);

        Assert.Null(autoUpd.GetSnapshot().Settings.LastCheckSummary);
        await autoUpd.ReloadSnapshotFromDiskAsync();
        Assert.Equal("Worker OK", autoUpd.GetSnapshot().Settings.LastCheckSummary);
        Assert.Equal(30, autoUpd.GetSnapshot().Settings.CheckIntervalMinutes);
    }

    [Fact]
    public void CreateJunction_SupportsPathsLongerThanMaxPath260()
    {
        if (!OperatingSystem.IsWindows()) return;

        string target = Path.Combine(root, "long-target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "marker.txt"), "long-ok");

        string deepParent = Path.Combine(
            root,
            new string('a', 55),
            new string('b', 55),
            new string('c', 55),
            new string('d', 55));
        string longJunction = Path.Combine(deepParent, "plugin-config-junction");
        Assert.True(longJunction.Length > 260, $"Expected >260 chars, got {longJunction.Length}");

        DirectoryJunctionHelper.CreateJunction(longJunction, target);
        Assert.True(DirectoryJunctionHelper.IsReparsePoint(longJunction));
        Assert.False(DirectoryJunctionHelper.IsBrokenJunction(longJunction));
        Assert.Equal("long-ok", File.ReadAllText(Path.Combine(longJunction, "marker.txt")));

        Assert.True(DirectoryJunctionHelper.TryDeleteJunctionOnly(longJunction));
        Assert.True(File.Exists(Path.Combine(target, "marker.txt")));
    }

    [Fact]
    public void RedirectionGuardActive_ReportsBlockedIssueWithoutAutoRepair_AndStillDetectsDeletedTargets()
    {
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");

        // Create a genuinely dangling junction in srv-a
        string goneTarget = Path.Combine(root, "rg-deleted-target");
        Directory.CreateDirectory(goneTarget);
        string brokenLink = Path.Combine(InstancePluginRuntimeMaterializer.GetInstancePluginsDirectory(installation.Root, "srv-a"), "DeadLink");
        DirectoryJunctionHelper.CreateJunction(brokenLink, goneTarget);
        Directory.Delete(goneTarget, recursive: true);

        string validApiJunction = Path.Combine(InstancePluginRuntimeMaterializer.GetInstanceRuntimeRoot(installation.BaseDirectory, "srv-a"), "api");
        Assert.True(DirectoryJunctionHelper.IsReparsePoint(validApiJunction));

        try
        {
            DirectoryJunctionHelper.RedirectionGuardOverrideForTesting = true;

            Assert.True(DirectoryJunctionHelper.IsRedirectionGuardActive());
            Assert.False(DirectoryJunctionHelper.IsBrokenJunction(validApiJunction));
            Assert.True(DirectoryJunctionHelper.IsBrokenJunction(brokenLink));

            var report = InstancePluginRuntimeMaterializer.InspectHealth(installation, ["srv-a"]);
            Assert.False(report.IsHealthy);
            Assert.Contains(report.Issues, i => i.Kind == PluginLayoutIssueKind.RedirectionGuardBlocked && !i.CanAutoRepair);
            Assert.DoesNotContain(report.Issues, i => i.Kind == PluginLayoutIssueKind.BrokenJunction && i.Path.Equals(validApiJunction, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(report.Issues, i => i.Kind == PluginLayoutIssueKind.BrokenJunction && i.Path.Equals(brokenLink, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DirectoryJunctionHelper.RedirectionGuardOverrideForTesting = null;
        }
    }

    [Fact]
    public async Task PluginMutations_RefreshIdleInstanceRuntimes_SoInspectHealthStaysCleanAcrossRevisits()
    {
        var svc = new PluginManagerService();

        // Seed LegacyMod on shared base
        string sharedCss = InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory);
        string legacyDir = Path.Combine(sharedCss, "plugins", "LegacyMod");
        Directory.CreateDirectory(legacyDir);
        File.WriteAllBytes(Path.Combine(legacyDir, "LegacyMod.dll"), [1, 2, 3]);

        // Install Brics on srv-a and OtherMod as Global
        var bricsInstalled = await svc.ImportFromZipForScopeAsync(
            installation,
            WritePluginZip("Brics", "2.4.8", "{\"brics\":true}"),
            PluginScopeSelection.ForInstances(["srv-a"]));
        var otherInstalled = await svc.ImportFromZipForScopeAsync(
            installation,
            WritePluginZip("OtherMod", "1.0.0", "{\"other\":true}"),
            PluginScopeSelection.Global);

        // Materialize both instances
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-b");
        Assert.True(InstancePluginRuntimeMaterializer.InspectHealth(installation, ["srv-a", "srv-b"]).IsHealthy);

        // 1) Move Brics from srv-a -> srv-b (exact scenario that left dangling junctions on server-2b67eb61538f!)
        var movedToB = await svc.MigrateOrChangeScopeAsync(
            installation,
            bricsInstalled[0],
            PluginScopeSelection.ForInstances(["srv-b"]),
            readyFrameworks);
        Assert.Single(movedToB);
        Assert.Equal("srv-b", movedToB[0].TargetInstanceId);
        Assert.True(InstancePluginRuntimeMaterializer.InspectHealth(installation, ["srv-a", "srv-b"]).IsHealthy);
        Assert.DoesNotContain("Brics", InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-a"));
        Assert.Contains("Brics", InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-b"));

        // 2) Move Brics PerInstance -> Global
        var promotedGlobal = await svc.MigrateOrChangeScopeAsync(
            installation,
            movedToB[0],
            PluginScopeSelection.Global,
            readyFrameworks);
        Assert.Single(promotedGlobal);
        Assert.Equal(PluginScopeKind.Global, promotedGlobal[0].Scope);
        Assert.True(InstancePluginRuntimeMaterializer.InspectHealth(installation, ["srv-a", "srv-b"]).IsHealthy);
        Assert.Contains("Brics", InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-a"));
        Assert.Contains("Brics", InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-b"));

        // 3) Move OtherMod Global -> PerInstance(srv-a)
        var scopedOther = await svc.MigrateOrChangeScopeAsync(
            installation,
            otherInstalled[0],
            PluginScopeSelection.ForInstances(["srv-a"]),
            readyFrameworks);
        Assert.True(InstancePluginRuntimeMaterializer.InspectHealth(installation, ["srv-a", "srv-b"]).IsHealthy);
        Assert.Contains("OtherMod", InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-a"));
        Assert.DoesNotContain("OtherMod", InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-b"));

        // 4) Disable OtherMod on srv-a
        await svc.SetPluginEnabledAsync(installation, scopedOther[0], enable: false);
        Assert.True(InstancePluginRuntimeMaterializer.InspectHealth(installation, ["srv-a", "srv-b"]).IsHealthy);
        Assert.DoesNotContain("OtherMod", InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-a"));

        // 5) Remove OtherMod (disabled) on srv-a
        var disabledOther = (await svc.ScanPluginsAsync(installation, readyFrameworks)).Single(p => p.Name == "OtherMod");
        await svc.RemovePluginAsync(installation, disabledOther);
        Assert.True(InstancePluginRuntimeMaterializer.InspectHealth(installation, ["srv-a", "srv-b"]).IsHealthy);

        // 6) Repeated InspectHealth checks (simulating page revisit / app restart) remain clean
        Assert.True(InstancePluginRuntimeMaterializer.InspectHealth(installation, ["srv-a", "srv-b"]).IsHealthy);
    }

    [Fact]
    public async Task ParseServerLoadStates_DetectsCssRuntimeFailure_LoadedPlugins_AndMissingPlugins()
    {
        var svc = new PluginManagerService();
        var fwSvc = new FrameworkManagerService();

        // Install Metamod marker & CounterStrikeSharp marker already prepared in ctor
        string mmDir = Path.Combine(installation.BaseDirectory, "game", "csgo", "addons", "metamod", "bin", "win64");
        Directory.CreateDirectory(mmDir);
        File.WriteAllBytes(Path.Combine(mmDir, "metamod.2.cs2.dll"), [1, 2, 3]);

        await svc.ImportFromZipForScopeAsync(installation, WritePluginZip("Brics", "2.4.8"), PluginScopeSelection.ForInstances(["srv-a"]));
        await svc.ImportFromZipForScopeAsync(installation, WritePluginZip("OtherMod", "1.0.0"), PluginScopeSelection.Global);

        // Case A: Metamod lists CounterStrikeSharp, BUT css_plugins returns "Unknown command" (hostfxr.dll failed!)
        string[] metaVer = ["Metamod:Source version 2.0.0.1494"];
        string[] metaList = ["Listing 1 plugin:", "[01] CounterStrikeSharp (v1.0.381) by roflmuffin"];
        string[] cssUnknown = ["Unknown command 'css_plugins'"];

        var failStates = PluginManagerService.ParseServerLoadStates(metaVer, metaList, cssUnknown);
        var fwFail = await fwSvc.InspectAsync(installation, available: null, failStates);
        var cssFail = fwFail.Single(f => f.Kind == FrameworkKind.CounterStrikeSharp);
        Assert.Equal(PluginServerLoadState.FailedToLoad, cssFail.ServerLoadState);
        Assert.Contains("css_plugins", cssFail.ServerLoadDetail, StringComparison.OrdinalIgnoreCase);

        var pluginsFail = await svc.ScanPluginsAsync(installation, fwFail, metaList, cssUnknown, rconInstanceId: "srv-a");
        var bricsFail = pluginsFail.Single(p => p.Name == "Brics");
        var otherFail = pluginsFail.Single(p => p.Name == "OtherMod");
        Assert.Equal(PluginServerLoadState.FailedToLoad, bricsFail.ServerLoadState);
        Assert.Equal(PluginServerLoadState.FailedToLoad, otherFail.ServerLoadState);
        Assert.Contains(".NET", bricsFail.ServerLoadDetail, StringComparison.OrdinalIgnoreCase);

        // Case B: Both plugins loaded cleanly
        string[] cssLoaded =
        [
            "List of all plugins currently loaded by CounterStrikeSharp: 2 plugins loaded.",
            "[#1:LOADED]: \"Brics\" (2.4.8) by EmersinCarvalho",
            "[#2:LOADED]: \"OtherMod\" (1.0.0) by Dev"
        ];
        var okStates = PluginManagerService.ParseServerLoadStates(metaVer, metaList, cssLoaded);
        var fwOk = await fwSvc.InspectAsync(installation, available: null, okStates);
        Assert.Equal(PluginServerLoadState.ConfirmedLoaded, fwOk.Single(f => f.Kind == FrameworkKind.CounterStrikeSharp).ServerLoadState);

        var pluginsOk = await svc.ScanPluginsAsync(installation, fwOk, metaList, cssLoaded, rconInstanceId: "srv-a");
        Assert.Equal(PluginServerLoadState.ConfirmedLoaded, pluginsOk.Single(p => p.Name == "Brics").ServerLoadState);
        Assert.Equal(PluginServerLoadState.ConfirmedLoaded, pluginsOk.Single(p => p.Name == "OtherMod").ServerLoadState);

        // Case C: OtherMod loaded, Brics missing from css_plugins list
        string[] cssPartial =
        [
            "List of all plugins currently loaded by CounterStrikeSharp: 1 plugin loaded.",
            "[#1:LOADED]: \"OtherMod\" (1.0.0) by Dev"
        ];
        var partialPlugins = await svc.ScanPluginsAsync(installation, fwOk, metaList, cssPartial, rconInstanceId: "srv-a");
        Assert.Equal(PluginServerLoadState.ConfirmedLoaded, partialPlugins.Single(p => p.Name == "OtherMod").ServerLoadState);
        Assert.Equal(PluginServerLoadState.ConfirmedNotLoaded, partialPlugins.Single(p => p.Name == "Brics").ServerLoadState);
    }
}
