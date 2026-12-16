using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class ExtensionsTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "ext-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    private Installation PrepareBaseWithGameInfo()
    {
        var install = new Installation(root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        string csgo = Path.Combine(install.BaseDirectory, "game", "csgo");
        Directory.CreateDirectory(csgo);
        File.WriteAllText(Path.Combine(csgo, "gameinfo.gi"),
            "\"GameInfo\"\n{\n\tFileSystem\n\t{\n\t\tSearchPaths\n\t\t{\n\t\t\tGame_LowViolence csgo_lv\n\t\t\tGame csgo\n\t\t}\n\t}\n}\n");
        return install;
    }

    private static byte[] CreateZipBytes(params (string Entry, string Content, int ExternalAttrs)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (entryName, content, attrs) in entries)
            {
                var entry = zip.CreateEntry(entryName);
                if (attrs != 0) entry.ExternalAttributes = attrs;
                using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                sw.Write(content);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task ArchiveSecurityBlocksZipSlipSymlinksSizeLimitsAndBadUrls()
    {
        Assert.Throws<InvalidDataException>(() => ArchiveSecurity.ValidateOfficialHttpsUri("http://github.com/test.zip"));
        Assert.Throws<InvalidDataException>(() => ArchiveSecurity.ValidateOfficialHttpsUri("https://evil.example.com/test.zip"));
        Assert.NotNull(ArchiveSecurity.ValidateOfficialHttpsUri("https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0/css.zip"));

        // Zip Slip
        byte[] traversalZip = CreateZipBytes(("../../evil.txt", "pwn", 0));
        using (var ms = new MemoryStream(traversalZip))
            Assert.Throws<InvalidDataException>(() => ArchiveSecurity.ExtractZipSafely(ms, Path.Combine(root, "ext1")));

        // Absolute path
        byte[] absZip = CreateZipBytes(("C:/evil.txt", "pwn", 0));
        using (var ms = new MemoryStream(absZip))
            Assert.Throws<InvalidDataException>(() => ArchiveSecurity.ExtractZipSafely(ms, Path.Combine(root, "ext2")));

        // UNIX symlink mode (0120777 << 16 = 0xA1FF0000)
        byte[] symZip = CreateZipBytes(("addons/link", "/etc/passwd", unchecked((int)0xA1FF0000)));
        using (var ms = new MemoryStream(symZip))
            Assert.Throws<InvalidDataException>(() => ArchiveSecurity.ExtractZipSafely(ms, Path.Combine(root, "ext3")));

        // Size limit exceeded
        byte[] bigZip = CreateZipBytes(("addons/big.txt", new string('A', 2048), 0));
        using (var ms = new MemoryStream(bigZip))
            Assert.Throws<InvalidDataException>(() => ArchiveSecurity.ExtractZipSafely(ms, Path.Combine(root, "ext4"), maxExtractedBytes: 512));

        // Download size limit & SHA mismatch
        var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("payload"))
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ArchiveSecurity.DownloadValidatedBytesAsync(http, "https://github.com/a/b/releases/download/v1/p.zip", null, maxBytes: 3));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ArchiveSecurity.DownloadValidatedBytesAsync(http, "https://github.com/a/b/releases/download/v1/p.zip", new string('0', 64)));
    }

    [Fact]
    public async Task FrameworkManagerDetectsInstallsChecksApiCompatibilityRollsBackAndBlocksDuringRuntime()
    {
        var install = PrepareBaseWithGameInfo();
        var historyStore = new ExtensionHistoryStore();

        byte[] mmZip = CreateZipBytes(
            ("addons/metamod/bin/win64/metamod.2.cs2.dll", "mm-v1", 0),
            ("addons/metamod.vdf", "\"Plugin\" { }", 0));
        string mmSha = Convert.ToHexStringLower(SHA256.HashData(mmZip));

        byte[] cssZip = CreateZipBytes(
            ("addons/counterstrikesharp/bin/win64/counterstrikesharp.dll", "css-v1", 0),
            ("addons/metamod/counterstrikesharp.vdf", "\"Plugin\" { }", 0));
        string cssSha = Convert.ToHexStringLower(SHA256.HashData(cssZip));

        byte[] badCssZip = CreateZipBytes(("wrong/folder.txt", "broken", 0));
        string badCssSha = Convert.ToHexStringLower(SHA256.HashData(badCssZip));

        var handler = new FakeGitHubHandler(mmZip, mmSha, cssZip, cssSha, badCssZip);
        var manager = new FrameworkManagerService(new HttpClient(handler), historyStore);

        // Fetch releases & detect PLAPI mismatch warning (CSS expects 17, latest MM is 18)
        var releases = await manager.FetchLatestReleasesAsync();
        Assert.Equal("2.0.0.1450", releases[FrameworkKind.MetamodSource].Version);
        Assert.Equal(18, releases[FrameworkKind.MetamodSource].PluginApiVersion);
        Assert.Equal(17, releases[FrameworkKind.CounterStrikeSharp].PluginApiVersion);

        // Installing CSS before Metamod is rejected
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.InstallOrUpdateAsync(install, releases[FrameworkKind.CounterStrikeSharp]));

        // Install Metamod -> updates gameinfo.gi and creates backup
        await manager.InstallOrUpdateAsync(install, releases[FrameworkKind.MetamodSource]);
        Assert.True(FrameworkManagerService.IsGameInfoConfigured(Path.Combine(install.BaseDirectory, "game", "csgo", "gameinfo.gi")));

        // Install CSS -> succeeds
        await manager.InstallOrUpdateAsync(install, releases[FrameworkKind.CounterStrikeSharp]);
        var inspected = await manager.InspectAsync(install, releases);
        var cssStatus = inspected.First(f => f.Kind == FrameworkKind.CounterStrikeSharp);
        Assert.True(cssStatus.IsInstalled);
        Assert.True(cssStatus.HasCompatibilityWarning); // PLAPI 17 vs 18 warning

        // Failed staging validation leaves live CSS intact and logs Falha
        var badRelease = releases[FrameworkKind.CounterStrikeSharp] with
        {
            Version = "v9.9.9-bad",
            DownloadUrl = "https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v9.9.9/bad.zip",
            Sha256 = badCssSha
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.InstallOrUpdateAsync(install, badRelease));
        Assert.Equal("css-v1", File.ReadAllText(Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll")));

        // Mid-apply failure (corrupted gameinfo.gi without SearchPaths during Metamod update) rolls back Metamod files and logs Revertida
        string gameInfoPath = Path.Combine(install.BaseDirectory, "game", "csgo", "gameinfo.gi");
        string originalGameInfo = File.ReadAllText(gameInfoPath);
        File.WriteAllText(gameInfoPath, "\"GameInfo\" { }");
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.InstallOrUpdateAsync(install, releases[FrameworkKind.MetamodSource]));
        Assert.Equal("\"GameInfo\" { }", File.ReadAllText(gameInfoPath));
        File.WriteAllText(gameInfoPath, originalGameInfo);

        // Runtime lease blocks uninstall/install while a server is running
        using (install.AcquireRuntime())
        {
            await Assert.ThrowsAsync<IOException>(() => manager.UninstallAsync(install, FrameworkKind.CounterStrikeSharp));
        }

        // Cannot uninstall Metamod while CSS is still installed
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UninstallAsync(install, FrameworkKind.MetamodSource));

        // Uninstall CSS then Metamod cleanly removes gameinfo.gi entry
        await manager.UninstallAsync(install, FrameworkKind.CounterStrikeSharp);
        await manager.UninstallAsync(install, FrameworkKind.MetamodSource);
        Assert.False(FrameworkManagerService.IsGameInfoConfigured(Path.Combine(install.BaseDirectory, "game", "csgo", "gameinfo.gi")));

        var hist = await historyStore.LoadAsync(install.Root);
        Assert.Contains(hist, h => h.Status == "Revertida");
        Assert.Contains(hist, h => h.Operation == "Remoção" && h.Status == "Concluída");
    }

    [Fact]
    public async Task PluginManagerImportsTogglesRemovesDistinguishesServerLoadAndHandlesCancel()
    {
        var install = PrepareBaseWithGameInfo();
        var historyStore = new ExtensionHistoryStore();
        var fw = new FrameworkManagerService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), historyStore);
        var pm = new PluginManagerService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), historyStore);

        // Import local ZIP plugin before CSS framework exists -> marked with missing dependency warning
        byte[] pluginZip = CreateZipBytes(
            ("TestAdmin/TestAdmin.dll", "dll-bytes", 0),
            ("TestAdmin/plugin.json", """{"version":"1.2.3","author":"Tester","description":"Admin tools"}""", 0));
        string zipPath = Path.Combine(root, "TestAdmin.zip");
        await File.WriteAllBytesAsync(zipPath, pluginZip);

        var imported = await pm.ImportFromZipAsync(install, zipPath);
        Assert.Equal("TestAdmin", imported.Name);
        Assert.Equal("1.2.3", imported.Version);
        Assert.Equal("Tester", imported.Author);

        var frameworks = await fw.InspectAsync(install);
        var scanned = await pm.ScanPluginsAsync(install, frameworks);
        var item = Assert.Single(scanned);
        Assert.True(item.IsEnabled);
        Assert.True(item.HasMissingDependency);
        Assert.Equal(PluginServerLoadState.Unknown, item.ServerLoadState);

        // Distinguish installed vs confirmed loaded on server via RCON output
        var withServerCheck = await pm.ScanPluginsAsync(
            install, frameworks,
            metaListLines: ["[01] CounterStrikeSharp (1.0)"],
            cssPluginsLines: ["[#1: \"TestAdmin\" (1.2.3) by Tester]"]);
        Assert.Equal(PluginServerLoadState.ConfirmedLoaded, Assert.Single(withServerCheck).ServerLoadState);

        // Toggle disable / enable
        await pm.SetPluginEnabledAsync(install, item, false);
        Assert.True(Directory.Exists(Path.Combine(PluginManagerService.GetCssPluginsDirectory(install.BaseDirectory), "disabled", "TestAdmin")));

        var disabledList = await pm.ScanPluginsAsync(install, frameworks);
        Assert.False(Assert.Single(disabledList).IsEnabled);

        await pm.SetPluginEnabledAsync(install, Assert.Single(disabledList), true);
        Assert.True(Directory.Exists(Path.Combine(PluginManagerService.GetCssPluginsDirectory(install.BaseDirectory), "TestAdmin")));

        // Cancellation test
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pm.ImportFromZipAsync(install, zipPath, token: cts.Token));

        // Remove plugin preserves backup
        var toRemove = Assert.Single(await pm.ScanPluginsAsync(install, frameworks));
        await pm.RemovePluginAsync(install, toRemove);
        Assert.Empty(await pm.ScanPluginsAsync(install, frameworks));
    }

    [Fact]
    public async Task PluginConfigServiceValidatesJsonCfgIniTomlSavesWithBackupAndRestores()
    {
        var install = PrepareBaseWithGameInfo();
        string cfgDir = Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "configs", "plugins", "Demo");
        Directory.CreateDirectory(cfgDir);

        string jsonFile = Path.Combine(cfgDir, "settings.json");
        string cfgFile = Path.Combine(cfgDir, "rules.cfg");
        string iniFile = Path.Combine(cfgDir, "opts.ini");
        string tomlFile = Path.Combine(cfgDir, "plugin.toml");

        await File.WriteAllTextAsync(jsonFile, """{"enabled": true}""");
        await File.WriteAllTextAsync(cfgFile, "mp_warmup_pausetimer 0\n");
        await File.WriteAllTextAsync(iniFile, "[Main]\nport=27015\n");
        await File.WriteAllTextAsync(tomlFile, "[server]\nname = \"Lab\"\n");

        var svc = new PluginConfigService();
        var discovered = svc.DiscoverConfigs(install);
        Assert.Equal(4, discovered.Count);

        // Invalid syntax rejected before writing or backing up
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.SaveWithBackupAsync(install, jsonFile, "{bad json"));
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.SaveWithBackupAsync(install, cfgFile, "say \"unclosed"));
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.SaveWithBackupAsync(install, iniFile, "[unclosed"));
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.SaveWithBackupAsync(install, tomlFile, "bad_line_without_equals"));
        Assert.Equal("""{"enabled": true}""", await svc.ReadAsync(install, jsonFile));

        // Valid save creates .bak and RestoreBackupAsync reverts
        await svc.SaveWithBackupAsync(install, jsonFile, """{"enabled": false}""");
        Assert.True(File.Exists(jsonFile + ".bak"));
        Assert.Equal("""{"enabled": false}""", await svc.ReadAsync(install, jsonFile));

        string restored = await svc.RestoreBackupAsync(install, jsonFile);
        Assert.Equal("""{"enabled": true}""", restored);

        // Traversal outside addons blocked
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.ReadAsync(install, Path.Combine(install.BaseDirectory, "game", "csgo", "gameinfo.gi")));
    }

    [Fact]
    public async Task FrameworkInspectAndConfigDiscovery_DifferentiatesFiveStatesAndFindsMetamodIni()
    {
        string root = Path.Combine(Path.GetTempPath(), "cs2-ext-" + Guid.NewGuid().ToString("N"));
        try
        {
            var install = new Installation(root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
            string baseDir = install.BaseDirectory;
            Directory.CreateDirectory(Path.Combine(baseDir, "game", "csgo", "addons", "metamod", "bin", "win64"));
            Directory.CreateDirectory(Path.Combine(baseDir, "game", "csgo", "addons", "counterstrikesharp", "bin", "win64"));
            Directory.CreateDirectory(Path.Combine(baseDir, "game", "csgo", "addons", "cs2fixes", "bin", "win64"));

            File.WriteAllText(Path.Combine(baseDir, "game", "csgo", "gameinfo.gi"), "\"GameInfo\" { SearchPaths { Game_LowViolence csgo_lv\n Game csgo/addons/metamod\n Game csgo } }");
            File.WriteAllText(Path.Combine(baseDir, "game", "csgo", "addons", "metamod", "bin", "win64", "server.dll"), "mm");
            File.WriteAllText(Path.Combine(baseDir, "game", "csgo", "addons", "metamod", "metaplugins.ini"), "; Metamod plugins\n");
            File.WriteAllText(Path.Combine(baseDir, "game", "csgo", "addons", "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll"), "css");
            File.WriteAllText(Path.Combine(baseDir, "game", "csgo", "addons", "cs2fixes", "bin", "win64", "cs2fixes.dll"), "fx");

            var cfgSvc = new PluginConfigService();
            var discovered = cfgSvc.DiscoverConfigs(install);
            Assert.Contains(discovered, d => d.RelativePath.Replace('\\', '/').EndsWith("metamod/metaplugins.ini"));

            var fw = new FrameworkManagerService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));

            // Without server report: CS2Fixes shows unknown compatibility until server check; MM/CSS show disk state
            var unverified = await fw.InspectAsync(install);
            var fxDisk = unverified.First(f => f.Kind == FrameworkKind.Cs2Fixes);
            Assert.Contains("Compatibilidade desconhecida", fxDisk.ServerLoadLabel);

            // With RCON report: MM loaded, CSS failed, CS2Fixes loaded
            var states = PluginManagerService.ParseServerLoadStates(
                ["Metamod:Source version 2.0.0-dev+1494"],
                ["Listing 2 plugins:", "[01] CS2Fixes (2.2.1)", "[02] <FAILED> CounterStrikeSharp (error loading)"],
                []);
            var inspected = await fw.InspectAsync(install, null, states);
            Assert.Equal("Carregado no servidor", inspected.First(f => f.Kind == FrameworkKind.MetamodSource).ServerLoadLabel);
            Assert.Equal("Falha de carregamento", inspected.First(f => f.Kind == FrameworkKind.CounterStrikeSharp).ServerLoadLabel);
            Assert.Equal("Carregado no servidor", inspected.First(f => f.Kind == FrameworkKind.Cs2Fixes).ServerLoadLabel);

            // Unknown command "meta" means MM failed to load
            var mmFailStates = PluginManagerService.ParseServerLoadStates(
                ["Unknown command \"meta\""],
                ["Unknown command \"meta\""],
                []);
            var failedInspect = await fw.InspectAsync(install, null, mmFailStates);
            Assert.Equal("Falha de carregamento", failedInspect.First(f => f.Kind == FrameworkKind.MetamodSource).ServerLoadLabel);
            Assert.Equal("Não carregado no servidor", failedInspect.First(f => f.Kind == FrameworkKind.CounterStrikeSharp).ServerLoadLabel);

            // Real CounterStrikeSharp [#N:STATUS]: "PluginName" (v) bracket syntax & case-insensitive plugin.json metadata
            string labPluginDir = Path.Combine(baseDir, "game", "csgo", "addons", "counterstrikesharp", "plugins", "LabStatusPlugin");
            Directory.CreateDirectory(labPluginDir);
            File.WriteAllText(Path.Combine(labPluginDir, "LabStatusPlugin.dll"), "labdll");
            File.WriteAllText(Path.Combine(labPluginDir, "plugin.json"), """{"Name":"LabStatusPlugin","Version":"1.1.0","Author":"CS2Servers Lab","Description":"Desc"}""");

            var realCssStates = PluginManagerService.ParseServerLoadStates(
                ["Metamod:Source version 2.0.0-dev+1494"],
                ["Listing 1 plugin:", "  [01] CounterStrikeSharp (v1.0.381 @ 832d389) by Roflmuffin"],
                ["  List of all plugins currently loaded by CounterStrikeSharp: 2 plugins loaded.",
                 "  [#1:LOADED]: \"LabStatusPlugin\" (1.1.0) by CS2Servers Lab",
                 "  [#2:FAILED]: \"BrokenPlugin\" (0.1.0)"]);

            Assert.Equal(PluginServerLoadState.ConfirmedLoaded, realCssStates["LabStatusPlugin"].State);
            Assert.Equal(PluginServerLoadState.FailedToLoad, realCssStates["BrokenPlugin"].State);

            var pluginSvc = new PluginManagerService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
            var scanned = await pluginSvc.ScanPluginsAsync(install, inspected, ["  [01] CounterStrikeSharp (v1.0.381 @ 832d389)"],
                ["  [#1:LOADED]: \"LabStatusPlugin\" (1.1.0) by CS2Servers Lab"]);
            var labPl = Assert.Single(scanned, p => p.Name == "LabStatusPlugin");
            Assert.Equal("CS2Servers Lab", labPl.Author);
            Assert.Equal("1.1.0", labPl.Version);
            Assert.Equal(PluginServerLoadState.ConfirmedLoaded, labPl.ServerLoadState);

            // File-level symlink/reparse point check
            string linkTarget = Path.Combine(root, "real_target.txt");
            File.WriteAllText(linkTarget, "secret");
            string fileLink = Path.Combine(root, "file_reparse.txt");
            bool linkCreated = false;
            try
            {
                File.CreateSymbolicLink(fileLink, linkTarget);
                linkCreated = true;
            }
            catch (IOException)
            {
                // Privilege not elevated on non-Developer Mode Windows
            }
            if (linkCreated)
                Assert.Throws<IOException>(() => ArchiveSecurity.EnsureNoReparsePoints(fileLink));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class FakeGitHubHandler(
        byte[] mmZip, string mmSha,
        byte[] cssZip, string cssSha,
        byte[] badCssZip) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath + request.RequestUri.Query;
            if (path.EndsWith("mm.zip", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(mmZip) });
            if (path.EndsWith("css.zip", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(cssZip) });
            if (path.EndsWith("bad.zip", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(badCssZip) });

            string json;
            if (path.Contains("/roflmuffin/CounterStrikeSharp/releases/latest"))
            {
                json = $$"""{"tag_name":"v1.0.365","assets":[{"name":"counterstrikesharp-with-runtime-windows-v1.0.365.zip","browser_download_url":"https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0.365/css.zip","digest":"sha256:{{cssSha}}"}]}""";
            }
            else if (path.Contains("/roflmuffin/CounterStrikeSharp/contents/libraries/metamod-source"))
            {
                json = """{"sha":"abc123"}""";
            }
            else if (path.Contains("/alliedmodders/metamod-source/releases"))
            {
                json = $$"""[{"tag_name":"2.0.0.1450","draft":false,"assets":[{"name":"mmsource-2.0.0-git1450-windows.zip","browser_download_url":"https://github.com/alliedmodders/metamod-source/releases/download/2.0.0.1450/mm.zip","digest":"sha256:{{mmSha}}"}]}]""";
            }
            else if (path.Contains("ISmmPluginExt.h") && path.Contains("abc123"))
            {
                string hdr = Convert.ToBase64String(Encoding.UTF8.GetBytes("#define METAMOD_PLAPI_VERSION 17\n"));
                json = $$"""{"encoding":"base64","content":"{{hdr}}"}""";
            }
            else if (path.Contains("ISmmPluginExt.h"))
            {
                string hdr = Convert.ToBase64String(Encoding.UTF8.GetBytes("#define METAMOD_PLAPI_VERSION 18\n"));
                json = $$"""{"encoding":"base64","content":"{{hdr}}"}""";
            }
            else
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
