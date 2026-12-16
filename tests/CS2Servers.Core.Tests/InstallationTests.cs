using System.IO.Compression;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class InstallationTests
{
    private sealed class Runner(
        bool success,
        bool cancel,
        string? customMessage = null,
        bool createExe = true,
        string manifestContent = "\"StateFlags\" \"4\"\n\"buildid\" \"123\"",
        bool emitProgress = false) : IProcessRunner
    {
        public Task<int> RunAsync(string exe, string dir, IReadOnlyList<string> args, Action<string> output, CancellationToken token)
        {
            if (cancel) throw new OperationCanceledException();
            if (emitProgress)
            {
                output("Update state (0x61) downloading, progress: 42.50 (100 / 235)");
                output("Update state (0x5) verifying install, progress: 49.39 (50 / 101)");
            }
            if (success)
            {
                int dirIndex = args.ToList().IndexOf("+force_install_dir");
                string root = args[dirIndex + 1];
                if (createExe)
                {
                    Directory.CreateDirectory(Path.Combine(root, "game", "bin", "win64"));
                    File.WriteAllText(Path.Combine(root, "game", "bin", "win64", "cs2.exe"), "fake");
                }
                if (!string.IsNullOrEmpty(manifestContent))
                {
                    Directory.CreateDirectory(Path.Combine(root, "steamapps"));
                    File.WriteAllText(Path.Combine(root, "steamapps", "appmanifest_730.acf"), manifestContent);
                }
                output(customMessage ?? "Success! App '730' fully installed.");
            }
            return Task.FromResult(success ? 0 : 1);
        }
    }

    private sealed class SyncProgress(List<string> messages) : IProgress<string>
    {
        public void Report(string value) => messages.Add(value);
    }

    [Theory]
    [InlineData(true, false, "Success! App '730' fully installed.", "Concluída", true)]
    [InlineData(true, false, "Success! App '730' already up to date.", "Concluída", true)]
    [InlineData(false, false, null, "Falha", false)]
    [InlineData(false, true, null, "Cancelada", false)]
    public async Task RecordsVerifiedResult(bool success, bool cancel, string? msg, string expected, bool expectedVerified)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var progressLog = new List<string>();
            var install = new Installation(root, new Runner(success, cancel, msg, emitProgress: true), _ => Installation.FreshInstallRequiredBytes);
            install.PrepareRoot();
            Directory.CreateDirectory(install.SteamDirectory);
            File.WriteAllText(Path.Combine(install.SteamDirectory, "steamcmd.exe"), "fake");

            var result = await install.InstallAsync(new SyncProgress(progressLog), default);
            Assert.Equal(expected, result.Status);
            Assert.Single(await install.HistoryAsync());

            var inspection = await install.InspectAsync();
            Assert.Equal(expectedVerified, inspection.IsBaseVerified);
            if (success)
            {
                Assert.Contains(progressLog, p => p == "SteamCMD a transferir: 42.50%");
                Assert.Contains(progressLog, p => p == "SteamCMD a validar: 49.39%");
            }

            using var lease = install.AcquireRuntime();
            await Assert.ThrowsAsync<IOException>(() => install.InstallAsync(null, default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RejectsMissingExecutableOrIncompleteManifestAndInsufficientDiskSpace()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var missingExe = new Installation(root, new Runner(true, false, createExe: false), _ => Installation.FreshInstallRequiredBytes);
            missingExe.PrepareRoot();
            Directory.CreateDirectory(missingExe.SteamDirectory);
            File.WriteAllText(Path.Combine(missingExe.SteamDirectory, "steamcmd.exe"), "fake");
            var r1 = await missingExe.InstallAsync(null, default);
            Assert.Equal("Falha", r1.Status);
            Assert.False((await missingExe.InspectAsync()).IsBaseVerified);

            var badManifest = new Installation(root, new Runner(true, false, manifestContent: "\"StateFlags\" \"2\"\n\"buildid\" \"123\""), _ => Installation.FreshInstallRequiredBytes);
            var r2 = await badManifest.InstallAsync(null, default);
            Assert.Equal("Falha", r2.Status);
            Assert.False((await badManifest.InspectAsync()).IsBaseVerified);

            var wrongAppId = new Installation(root, new Runner(true, false, manifestContent: "\"appid\" \"740\"\n\"StateFlags\" \"4\"\n\"buildid\" \"123\""), _ => Installation.FreshInstallRequiredBytes);
            var rWrongApp = await wrongAppId.InstallAsync(null, default);
            Assert.Equal("Falha", rWrongApp.Status);
            Assert.False((await wrongAppId.InspectAsync()).IsBaseVerified);

            var lowSpace = new Installation(root, new Runner(true, false), _ => 1024);
            var r3 = await lowSpace.InstallAsync(null, default);
            Assert.Equal("Falha", r3.Status);
            Assert.Contains("80 GiB", r3.Message);

            // Successful install followed by update with 15 GiB free succeeds (10 GiB update threshold)
            var ok = new Installation(root, new Runner(true, false), _ => Installation.FreshInstallRequiredBytes);
            Assert.Equal("Concluída", (await ok.InstallAsync(null, default)).Status);
            var updateOk = new Installation(root, new Runner(true, false, "Success! App '730' already up to date."), _ => 15L * 1024 * 1024 * 1024);
            Assert.Equal("Concluída", (await updateOk.InstallAsync(null, default)).Status);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task DetectsInterruptedOperationAsUnverified()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var install = new Installation(root, new Runner(true, false));
            install.PrepareRoot();
            await File.WriteAllTextAsync(install.OperationPath, "Em curso. Se o gestor tiver sido fechado, a base deve ser verificada novamente.");
            var inspection = await install.InspectAsync();
            Assert.Contains("interrompida", inspection.OperationStatus);
            Assert.False(inspection.IsBaseVerified);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void RefusesInvalidRootsAndNonemptyUnownedDirectory()
    {
        Assert.Throws<IOException>(() => new Installation("relative/path"));
        Assert.Throws<IOException>(() => new Installation(@"\\server\share\cs2"));
        Assert.Throws<IOException>(() => new Installation(@"C:\"));

        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "production"), "unchanged");
            Assert.Throws<IOException>(() => new Installation(root).PrepareRoot());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PartialPreallocatedFilesReduceRequiredFreeSpaceOnResume()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var install = new Installation(root, new Runner(true, false), _ => 75L * 1024 * 1024 * 1024);
            install.PrepareRoot();
            Directory.CreateDirectory(install.SteamDirectory);
            File.WriteAllText(Path.Combine(install.SteamDirectory, "steamcmd.exe"), "fake");

            // Seed 10 GiB-equivalent check via partial sparse file (60 GiB sparse length in BaseDirectory) -> required drops from 80 GiB to 20 GiB
            Directory.CreateDirectory(install.BaseDirectory);
            using (var fs = File.Create(Path.Combine(install.BaseDirectory, "partial.bin")))
                fs.SetLength(60L * 1024 * 1024 * 1024);

            var inspection = await install.InspectAsync();
            Assert.Equal(20L * 1024 * 1024 * 1024, inspection.RequiredFreeBytes);

            var resumeInstall = new Installation(root, new Runner(true, false), _ => 25L * 1024 * 1024 * 1024);
            var res = await resumeInstall.InstallAsync(null, default);
            Assert.Equal("Concluída", res.Status);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void SteamCmdZipExtractionRejectsPathTraversal()
    {
        string dest = Path.Combine(AppContext.BaseDirectory, "steam-zip-slip-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var bad = zip.CreateEntry("../outside.exe");
                using var w = new StreamWriter(bad.Open());
                w.Write("malicious");
            }
            ms.Position = 0;

            Assert.Throws<InvalidDataException>(() =>
                ArchiveSecurity.ExtractZipSafely(ms, dest, maxExtractedBytes: 64L * 1024 * 1024, maxEntries: 64));
        }
        finally
        {
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
        }
    }
}
