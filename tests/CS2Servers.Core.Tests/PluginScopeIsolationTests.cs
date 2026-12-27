using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class PluginScopeIsolationTests : IDisposable
{
    private readonly string root;
    private readonly string profileDir;
    private readonly Installation installation;
    private readonly FrameworkStatus[] readyFrameworks;

    public PluginScopeIsolationTests()
    {
        root = Path.Combine(Path.GetTempPath(), "cs2-scope-test-" + Guid.NewGuid().ToString("N"));
        profileDir = Path.Combine(root, "profile");
        string installRoot = Path.Combine(root, "install");
        Directory.CreateDirectory(profileDir);
        installation = new Installation(installRoot);
        installation.PrepareRoot();

        // Simulate Metamod:Source + CounterStrikeSharp installed in shared base
        string sharedCss = InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory);
        Directory.CreateDirectory(Path.Combine(sharedCss, "bin", "win64"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "api"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "dotnet"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "configs"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "plugins"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "gamedata"));
        Directory.CreateDirectory(Path.Combine(sharedCss, "shared"));

        File.WriteAllBytes(Path.Combine(sharedCss, "bin", "win64", "counterstrikesharp.dll"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(sharedCss, "configs", "core.json"), "{\"PluginAutoLoadEnabled\":true}");
        File.WriteAllText(Path.Combine(sharedCss, "gamedata", "shared.json"), "{\"ok\":true}");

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

    private byte[] BuildPluginZip(string pluginName, string version, string? configJson = null)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var dll = zip.CreateEntry($"addons/counterstrikesharp/plugins/{pluginName}/{pluginName}.dll");
            using (var s = dll.Open())
                s.Write(Encoding.UTF8.GetBytes($"FAKE-DLL-{pluginName}-{version}"));

            var manifest = zip.CreateEntry($"addons/counterstrikesharp/plugins/{pluginName}/plugin.json");
            using (var s = manifest.Open())
                s.Write(Encoding.UTF8.GetBytes($"{{\"version\":\"{version}\",\"author\":\"Test\",\"description\":\"Test plugin\"}}"));

            var deps = zip.CreateEntry($"addons/counterstrikesharp/plugins/{pluginName}/{pluginName}.deps.json");
            using (var s = deps.Open())
                s.Write(Encoding.UTF8.GetBytes($"{{\"version\":\"{version}\"}}"));

            if (configJson is not null)
            {
                var cfg = zip.CreateEntry($"addons/counterstrikesharp/configs/plugins/{pluginName}/{pluginName}.json");
                using var s = cfg.Open();
                s.Write(Encoding.UTF8.GetBytes(configJson));
            }
        }
        return ms.ToArray();
    }

    private string WriteZipFile(string name, string version, string? configJson = null)
    {
        string path = Path.Combine(root, $"{name}-{version}-{Guid.NewGuid():N}.zip");
        File.WriteAllBytes(path, BuildPluginZip(name, version, configJson));
        return path;
    }

    [Fact]
    public void DirectoryJunctionHelper_SafeDeletePreservesTargetFiles()
    {
        string target = Path.Combine(root, "junc-target");
        string container = Path.Combine(root, "junc-container");
        string link = Path.Combine(container, "link-to-target");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(container);
        string sentinel = Path.Combine(target, "keep.txt");
        File.WriteAllText(sentinel, "preserve-me");

        DirectoryJunctionHelper.CreateJunction(link, target);
        Assert.True(DirectoryJunctionHelper.IsReparsePoint(link));
        Assert.True(File.Exists(Path.Combine(link, "keep.txt")));

        DirectoryJunctionHelper.SafeDeleteDirectoryPreservingJunctionTargets(container);
        Assert.False(Directory.Exists(container));
        Assert.True(File.Exists(sentinel));
        Assert.Equal("preserve-me", File.ReadAllText(sentinel));
    }

    [Fact]
    public async Task MaterializeForInstance_IsolatesGlobalOnlyAAndOnlyB()
    {
        var svc = new PluginManagerService();
        string zGlobal = WriteZipFile("GlobalPlugin", "1.0.0", "{\"mode\":\"global\"}");
        string zA = WriteZipFile("OnlyA", "1.0.0", "{\"owner\":\"A\"}");
        string zB = WriteZipFile("OnlyB", "1.0.0", "{\"owner\":\"B\"}");

        await svc.ImportFromZipForScopeAsync(installation, zGlobal, PluginScopeSelection.Global);
        await svc.ImportFromZipForScopeAsync(installation, zA, PluginScopeSelection.ForInstances(["srv-a"]));
        await svc.ImportFromZipForScopeAsync(installation, zB, PluginScopeSelection.ForInstances(["srv-b"]));

        string? relA = InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");
        string? relB = InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-b");

        Assert.Equal("/addons/cs2servers-instances/srv-a/counterstrikesharp", relA);
        Assert.Equal("/addons/cs2servers-instances/srv-b/counterstrikesharp", relB);

        var loadedA = InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-a");
        var loadedB = InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-b");

        Assert.Equal(["GlobalPlugin", "OnlyA"], loadedA);
        Assert.Equal(["GlobalPlugin", "OnlyB"], loadedB);

        // Verify +css_basepath launch argument & reserved cfg guard
        var instA = new CatalogInstance("srv-a", "A", "A", "de_mirage", "casual", 27115, 10, 64, false, [], false);
        var argsA = ServerConfigGenerator.BuildLaunchArguments(instA, null, null, relA);
        int bpIdx = argsA.ToList().IndexOf("+css_basepath");
        Assert.True(bpIdx >= 0);
        Assert.Equal(relA, argsA[bpIdx + 1]);

        string cfg = ServerConfigGenerator.BuildServerCfgContent(new InstanceLaunchProfile(instA, "", "css_basepath /evil\nsv_gravity 800"));
        Assert.DoesNotContain("css_basepath", cfg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sv_gravity 800", cfg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PerInstancePlugins_KeepIndependentVersionsConfigsAndRconStates()
    {
        var svc = new PluginManagerService();
        string z1 = WriteZipFile("SharedTool", "1.0.0", "{\"tag\":\"v1\"}");
        await svc.ImportFromZipForScopeAsync(installation, z1, PluginScopeSelection.ForInstances(["srv-a", "srv-b"]));

        // Upgrade ONLY srv-a to 2.0.0 and edit srv-a config
        string z2 = WriteZipFile("SharedTool", "2.0.0", "{\"tag\":\"v2\"}");
        await svc.ImportFromZipForScopeAsync(installation, z2, PluginScopeSelection.ForInstances(["srv-a"]));

        string cfgA = Path.Combine(InstancePluginRuntimeMaterializer.GetInstanceConfigsDirectory(installation.Root, "srv-a"), "SharedTool", "SharedTool.json");
        string cfgB = Path.Combine(InstancePluginRuntimeMaterializer.GetInstanceConfigsDirectory(installation.Root, "srv-b"), "SharedTool", "SharedTool.json");
        File.WriteAllText(cfgA, "{\"tag\":\"custom-A\"}");

        var scanned = await svc.ScanPluginsAsync(
            installation,
            readyFrameworks,
            metaListLines: ["Listing 1 plugin:", "[01] CounterStrikeSharp (v1.0.381)"],
            cssPluginsLines: ["[#1:LOADED]: \"SharedTool\" (2.0.0)"],
            rconInstanceId: "srv-a");

        var pA = scanned.Single(p => p.TargetInstanceId == "srv-a");
        var pB = scanned.Single(p => p.TargetInstanceId == "srv-b");

        Assert.Equal("css:sharedtool@srv-a", pA.Id);
        Assert.Equal("css:sharedtool@srv-b", pB.Id);
        Assert.Equal("2.0.0", pA.DisplayVersion);
        Assert.Equal("1.0.0", pB.DisplayVersion);
        Assert.Contains("custom-A", File.ReadAllText(cfgA));
        Assert.Contains("v1", File.ReadAllText(cfgB));
        Assert.Equal(PluginServerLoadState.ConfirmedLoaded, pA.ServerLoadState);
        Assert.Equal(PluginServerLoadState.Unknown, pB.ServerLoadState);

        // Disabling srv-a does NOT disable srv-b
        await svc.SetPluginEnabledAsync(installation, pA, enable: false);
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-b");
        Assert.Empty(InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-a"));
        Assert.Equal(["SharedTool"], InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-b"));

        // PluginConfigService discovers configs strictly per instance
        var cfgSvc = new PluginConfigService();
        var discoveredA = cfgSvc.DiscoverConfigs(installation, "SharedTool", PluginScopeKind.PerInstance, "srv-a");
        Assert.Single(discoveredA);
        Assert.StartsWith("[srv-a]", discoveredA[0].RelativePath);
    }

    [Fact]
    public async Task LegacySharedPlugin_StaysExplicitUntilMigrated_AndMigrationRemovesSharedCopy()
    {
        // Seed a legacy plugin on disk + metadata WITHOUT Scope field (exact pre-scope format)
        string sharedPlugins = Path.Combine(InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory), "plugins", "LegacyMod");
        string sharedCfg = Path.Combine(InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory), "configs", "plugins", "LegacyMod");
        Directory.CreateDirectory(sharedPlugins);
        Directory.CreateDirectory(sharedCfg);
        File.WriteAllBytes(Path.Combine(sharedPlugins, "LegacyMod.dll"), [9, 8, 7, 6]);
        File.WriteAllText(Path.Combine(sharedCfg, "LegacyMod.json"), "{\"preserved\":true}");
        string metaJson = """
            [
              {
                "Id": "css:legacymod",
                "Name": "LegacyMod",
                "Framework": "CounterStrikeSharp",
                "Version": "1.2.3",
                "Author": "LegacyAuthor",
                "Description": "Pre-scope plugin",
                "Dependencies": ["CounterStrikeSharp"],
                "SourceKind": 1,
                "SourceReference": "LegacyMod.zip"
              }
            ]
            """;
        File.WriteAllText(Path.Combine(installation.Root, "plugins-metadata.json"), metaJson);

        var svc = new PluginManagerService();
        var before = (await svc.ScanPluginsAsync(installation, readyFrameworks)).Single(p => p.Name == "LegacyMod");
        Assert.Equal(PluginScopeKind.LegacyShared, before.Scope);
        Assert.True(before.IsLegacyUnmigrated);

        // Migrate ONLY to srv-a -> shared copy must be removed so srv-b does NOT load it
        var migrated = await svc.MigrateOrChangeScopeAsync(installation, before, PluginScopeSelection.ForInstances(["srv-a"]), readyFrameworks);
        Assert.Single(migrated);
        Assert.Equal(PluginScopeKind.PerInstance, migrated[0].Scope);
        Assert.Equal("srv-a", migrated[0].TargetInstanceId);
        Assert.False(Directory.Exists(sharedPlugins));
        Assert.False(Directory.Exists(sharedCfg));

        string cfgA = Path.Combine(InstancePluginRuntimeMaterializer.GetInstanceConfigsDirectory(installation.Root, "srv-a"), "LegacyMod", "LegacyMod.json");
        Assert.True(File.Exists(cfgA));
        Assert.Contains("\"preserved\":true", File.ReadAllText(cfgA));

        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-b");
        Assert.Equal(["LegacyMod"], InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-a"));
        Assert.Empty(InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-b"));

        // Promote back to Global -> visible on both srv-a and srv-b
        var promoted = await svc.MigrateOrChangeScopeAsync(installation, migrated[0], PluginScopeSelection.Global, readyFrameworks);
        Assert.Single(promoted);
        Assert.Equal(PluginScopeKind.Global, promoted[0].Scope);
        Assert.True(Directory.Exists(sharedPlugins));
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-b");
        Assert.Equal(["LegacyMod"], InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-a"));
        Assert.Equal(["LegacyMod"], InstancePluginRuntimeMaterializer.ListMaterializedPluginNames(installation.BaseDirectory, "srv-b"));
    }

    [Fact]
    public async Task BackupService_SkipsRuntimeJunctions_AndPreservesPerInstanceStores()
    {
        var svc = new PluginManagerService();
        await svc.ImportFromZipForScopeAsync(installation, WriteZipFile("GlobP", "1.0.0"), PluginScopeSelection.Global);
        await svc.ImportFromZipForScopeAsync(installation, WriteZipFile("OnlyA", "1.0.0", "{\"a\":1}"), PluginScopeSelection.ForInstances(["srv-a"]));
        await svc.ImportFromZipForScopeAsync(installation, WriteZipFile("OnlyB", "1.0.0", "{\"b\":2}"), PluginScopeSelection.ForInstances(["srv-b"]));

        // Materialize runtime junctions (MUST NOT be duplicated or followed during backup!)
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-a");
        InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, "srv-b");

        // Seed minimal instances.json
        File.WriteAllText(Path.Combine(profileDir, "instances.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            instances = new[]
            {
                new { id = "srv-a", name = "Srv A", config = new { port = 27115 } },
                new { id = "srv-b", name = "Srv B", config = new { port = 27125 } }
            }
        }));

        var backupSvc = new BackupService(
            profileDir,
            () => installation,
            lifecycle: null,
            () => true,
            freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        string storageDir = Path.Combine(root, "backups");
        var entry = await backupSvc.CreateBackupAsync(new CreateBackupRequest(
            "SingleA",
            "Backup apenas srv-a",
            BackupMode.SingleInstance,
            BackupComponents.Instances | BackupComponents.Extensions,
            BackupPortabilityMode.LocalProtected,
            "srv-a",
            storageDir,
            null));

        using var zip = ZipFile.OpenRead(entry.FilePath);
        var names = zip.Entries.Select(e => e.FullName).ToArray();
        Assert.DoesNotContain(names, n => n.Contains(InstancePluginRuntimeMaterializer.RuntimeInstancesFolderName, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(names, n => n.Contains("instances/srv-a/plugins-store/plugins/OnlyA/OnlyA.dll", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("instances/srv-b/plugins-store", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(names, n => n.Contains("addons/counterstrikesharp/plugins/GlobP/GlobP.dll", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InstanceScopedMaintenance_AllowsNonOverlappingOperations_WithoutBlockingOtherServer()
    {
        var profiles = new[]
        {
            new InstanceLaunchProfile(new CatalogInstance("srv-a", "Srv A", "Srv A", "de_mirage", "casual", 27115, 10, 64, false, [], false), "", ""),
            new InstanceLaunchProfile(new CatalogInstance("srv-b", "Srv B", "Srv B", "de_dust2", "casual", 27125, 10, 64, false, [], false), "", "")
        };
        var lifecycle = new InstanceLifecycleManager(() => installation);
        var autoRecovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => true);
        await using var orchestrator = new MaintenanceOrchestratorService(
            profileDir,
            () => installation,
            () => profiles,
            lifecycle,
            autoRecovery,
            freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var taskA = orchestrator.ExecuteCoordinatedActionAsync(
            new MaintenanceOperationRequest(
                MaintenanceOperationKind.PluginScopeChange,
                MaintenanceOperationOrigin.Manual,
                "Scope A",
                installation.BaseDirectory,
                ["srv-a"],
                ForceAuthorization: true,
                IsInstanceScopedOnly: true),
            async (_, ctx, _) =>
            {
                enteredA.TrySetResult();
                await releaseA.Task;
                return (true, new MaintenanceHandlerResult(true, "A ok"));
            });

        await enteredA.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(orchestrator.IsInstanceStartBlocked("srv-a"));
        Assert.False(orchestrator.IsInstanceStartBlocked("srv-b"));

        releaseA.TrySetResult();
        Assert.True(await taskA);
    }

    [Fact]
    public async Task ScopeConflictGuard_RejectsGlobalInstallWhenPerInstanceCopyExists()
    {
        var svc = new PluginManagerService();
        string z1 = WriteZipFile("ConflictMod", "1.0.0");
        await svc.ImportFromZipForScopeAsync(installation, z1, PluginScopeSelection.ForInstances(["srv-a"]));

        var ex = await Assert.ThrowsAsync<IOException>(() =>
            svc.ImportFromZipForScopeAsync(installation, z1, PluginScopeSelection.Global));
        Assert.Contains("Alterar âmbito", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Vice-versa: installing PerInstance when Global/Legacy exists must also reject
        string z2 = WriteZipFile("GlobalOnly", "1.0.0");
        await svc.ImportFromZipForScopeAsync(installation, z2, PluginScopeSelection.Global);
        var ex2 = await Assert.ThrowsAsync<IOException>(() =>
            svc.ImportFromZipForScopeAsync(installation, z2, PluginScopeSelection.ForInstances(["srv-b"])));
        Assert.Contains("Migrar âmbito", ex2.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InterruptedPerInstanceUpdate_RestoresOnlyAffectedInstance_AndKeepsOtherHealthy()
    {
        var pluginSvc = new PluginManagerService();
        string z1 = WriteZipFile("SharedMod", "1.0.0", "{\"tag\":\"v1\"}");
        await pluginSvc.ImportFromZipForScopeAsync(installation, z1, PluginScopeSelection.ForInstances(["srv-a", "srv-b"]));

        // Create a valid v1.0.0 snapshot for srv-a, then simulate corrupted mid-apply state on disk for srv-a
        string pluginDirA = Path.Combine(InstancePluginRuntimeMaterializer.GetInstancePluginsDirectory(installation.Root, "srv-a"), "SharedMod");
        string pluginDirB = Path.Combine(InstancePluginRuntimeMaterializer.GetInstancePluginsDirectory(installation.Root, "srv-b"), "SharedMod");
        string snapDirA = Path.Combine(installation.Root, "extensions-backups", "snap-sharedmod-a");
        ArchiveSecurity.CopyDirectorySafely(pluginDirA, snapDirA);
        File.WriteAllText(Path.Combine(pluginDirA, "SharedMod.dll"), "CORRUPTED-HALF-WRITE");
        File.WriteAllText(Path.Combine(pluginDirA, "plugin.json"), "{\"version\":\"2.0.0-broken\"}");

        // Record an interrupted Updating item for srv-a + a quarantine entry ONLY for srv-a
        var updateStore = new PluginUpdateStore();
        var now = DateTimeOffset.UtcNow;
        var doc = new PluginUpdateStoreDocument(
            PluginUpdateStore.CurrentSchemaVersion,
            new PluginAutoUpdateSettings(),
            [
                new PluginUpdateQueueItem(
                    "q-a-1", "css:sharedmod@srv-a", "SharedMod", "org/SharedMod", "1.0.0", "2.0.0",
                    "SharedMod.zip", "https://github.com/org/SharedMod/releases/download/2.0.0/SharedMod.zip",
                    null, PluginUpdatePolicy.Automatic, PluginUpdateQueueState.Updating, now, 1, null, null,
                    installation.BaseDirectory, SnapshotDirectory: snapDirA, PreviouslyEnabled: true,
                    Scope: PluginScopeKind.PerInstance, TargetInstanceId: "srv-a", ScopeLabel: "Instância: srv-a")
            ],
            [
                new QuarantinedPluginVersion(
                    "css:sharedmod@srv-a", "SharedMod", "org/SharedMod", "2.0.0", "abc123",
                    "Falha de carregamento apenas em srv-a", now, "Restaurada v1.0.0",
                    Scope: PluginScopeKind.PerInstance, TargetInstanceId: "srv-a", ScopeLabel: "Instância: srv-a")
            ],
            []);
        await updateStore.SaveAsync(installation.Root, doc);

        // Mark latest available = 2.0.0 on both metadata records to verify quarantine isolates srv-a from srv-b
        var metaPath = Path.Combine(installation.Root, "plugins-metadata.json");
        var metaRaw = File.ReadAllText(metaPath).Replace("\"LatestAvailableVersion\": null", "\"LatestAvailableVersion\": \"2.0.0\"");
        File.WriteAllText(metaPath, metaRaw);

        var profiles = new[]
        {
            new InstanceLaunchProfile(new CatalogInstance("srv-a", "A", "A", "de_mirage", "casual", 27115, 10, 64, false, [], false), "", ""),
            new InstanceLaunchProfile(new CatalogInstance("srv-b", "B", "B", "de_dust2", "casual", 27125, 10, 64, false, [], false), "", "")
        };
        var lifecycle = new InstanceLifecycleManager(() => installation);
        var autoRecovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => true);
        await using var autoUpdate = new PluginAutoUpdateService(
            () => installation,
            () => profiles,
            lifecycle,
            autoRecovery,
            rconService: null,
            new FrameworkManagerService(),
            pluginSvc,
            updateStore);

        await autoUpdate.InitializeAndRecoverAsync();

        // srv-a must be restored from snapshot; srv-b must be completely untouched
        Assert.Contains("FAKE-DLL-SharedMod-1.0.0", File.ReadAllText(Path.Combine(pluginDirA, "SharedMod.dll")));
        Assert.Contains("1.0.0", File.ReadAllText(Path.Combine(pluginDirA, "plugin.json")));
        Assert.Contains("FAKE-DLL-SharedMod-1.0.0", File.ReadAllText(Path.Combine(pluginDirB, "SharedMod.dll")));

        var snap = autoUpdate.GetSnapshot();
        Assert.Equal(PluginUpdateQueueState.Restored, snap.Queue.Single(q => q.Id == "q-a-1").State);
        Assert.Equal("srv-a", snap.History.Single().TargetInstanceId);

        var annotated = await autoUpdate.GetAnnotatedPluginsAsync();
        var annA = annotated.Single(p => p.TargetInstanceId == "srv-a");
        var annB = annotated.Single(p => p.TargetInstanceId == "srv-b");
        Assert.True(annA.IsQuarantined);
        Assert.False(annB.IsQuarantined);
    }

    [Fact]
    public async Task SingleInstanceBackupRestore_RestoresOnlySrvA_PreservingSrvBFilesAndMetadata()
    {
        var pluginSvc = new PluginManagerService();
        await pluginSvc.ImportFromZipForScopeAsync(installation, WriteZipFile("ScopedCfg", "1.0.0", "{\"owner\":\"A-v1\"}"), PluginScopeSelection.ForInstances(["srv-a"]));
        await pluginSvc.ImportFromZipForScopeAsync(installation, WriteZipFile("ScopedCfg", "1.0.0", "{\"owner\":\"B-v1\"}"), PluginScopeSelection.ForInstances(["srv-b"]));

        File.WriteAllText(Path.Combine(profileDir, "instances.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            instances = new[]
            {
                new { id = "srv-a", name = "Srv A", config = new { port = 27115 } },
                new { id = "srv-b", name = "Srv B", config = new { port = 27125 } }
            }
        }));

        var backupSvc = new BackupService(
            profileDir,
            () => installation,
            lifecycle: null,
            () => true,
            freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        string storageDir = Path.Combine(root, "backups");
        var backupA = await backupSvc.CreateBackupAsync(new CreateBackupRequest(
            "SingleA-Restore",
            "Snapshot srv-a v1",
            BackupMode.SingleInstance,
            BackupComponents.Instances | BackupComponents.Extensions,
            BackupPortabilityMode.LocalProtected,
            "srv-a",
            storageDir,
            null));

        // Mutate BOTH srv-a and srv-b after backup
        string cfgA = Path.Combine(InstancePluginRuntimeMaterializer.GetInstanceConfigsDirectory(installation.Root, "srv-a"), "ScopedCfg", "ScopedCfg.json");
        string cfgB = Path.Combine(InstancePluginRuntimeMaterializer.GetInstanceConfigsDirectory(installation.Root, "srv-b"), "ScopedCfg", "ScopedCfg.json");
        File.WriteAllText(cfgA, "{\"owner\":\"A-MUTATED\"}");
        File.WriteAllText(cfgB, "{\"owner\":\"B-NEW-KEEP\"}");
        await pluginSvc.ImportFromZipForScopeAsync(installation, WriteZipFile("ScopedCfg", "2.0.0", "{\"owner\":\"B-NEW-KEEP\"}"), PluginScopeSelection.ForInstances(["srv-b"]));

        // Restore ONLY srv-a
        var result = await backupSvc.RestoreBackupAsync(
            backupA.FilePath,
            new RestoreOptions(
                BackupComponents.Instances | BackupComponents.Extensions,
                SingleInstanceId: "srv-a",
                ForceOverwriteExisting: true));

        Assert.True(result.Succeeded);
        Assert.Contains("A-v1", File.ReadAllText(cfgA));
        Assert.Contains("B-NEW-KEEP", File.ReadAllText(cfgB));

        var after = await pluginSvc.ScanPluginsAsync(installation, readyFrameworks);
        Assert.Equal("1.0.0", after.Single(p => p.TargetInstanceId == "srv-a").DisplayVersion);
        Assert.Equal("2.0.0", after.Single(p => p.TargetInstanceId == "srv-b").DisplayVersion);
    }
}
