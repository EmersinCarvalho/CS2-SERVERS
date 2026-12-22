using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Operations;
using CS2Servers.Core.SelfUpdate;

namespace CS2Servers.Core.Tests;

public sealed class InstallReinstallAndBaseSafetyTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "cs2v2-install-safety-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class FakeRegRunner : IProcessRunner
    {
        public Dictionary<string, string> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<int> RunAsync(string fileName, string workingDirectory, IReadOnlyList<string> arguments, Action<string> onOutput, CancellationToken token)
        {
            var args = arguments.ToArray();
            if (args.Length >= 2 && args[0] == "query")
            {
                if (args.Length >= 4 && args[2] == "/v")
                {
                    if (Entries.TryGetValue(args[3], out var val))
                    {
                        onOutput($"    {args[3]}    REG_SZ    {val}");
                        return Task.FromResult(0);
                    }
                    return Task.FromResult(1);
                }
                foreach (var kv in Entries)
                    onOutput($"    {kv.Key}    REG_SZ    {kv.Value}");
                return Task.FromResult(0);
            }
            if (args.Length >= 6 && args[0] == "add")
            {
                Entries[args[3]] = args[7];
                return Task.FromResult(0);
            }
            if (args.Length >= 4 && args[0] == "delete")
            {
                return Task.FromResult(Entries.Remove(args[3]) ? 0 : 1);
            }
            return Task.FromResult(0);
        }
    }

    [Fact]
    public void BasePathSafetyValidator_HandlesAllSixStatuses_AndPreservesUnknownFiles()
    {
        // 1. V1 path blocked always
        var v1 = BasePathSafetyValidator.Assess(@"C:\CS2Manager\servidor");
        Assert.Equal(BasePathSafetyStatus.BlockedV1Path, v1.Status);
        Assert.False(v1.IsSafeForAutomaticWrite);
        Assert.False(v1.CanPrepareWithUserConsent);
        Assert.Contains("V1", v1.Message);

        // 2. Empty folder -> ReadyEmpty (preparable, not auto-writable until prepared)
        string emptyDir = Path.Combine(root, "empty-base");
        Directory.CreateDirectory(emptyDir);
        var emptyEval = BasePathSafetyValidator.Assess(emptyDir);
        Assert.Equal(BasePathSafetyStatus.ReadyEmpty, emptyEval.Status);
        Assert.False(emptyEval.IsSafeForAutomaticWrite);
        Assert.True(emptyEval.CanPrepareWithUserConsent);

        // 3. Recognized V2 residuals (like plugin-updates.json) -> RecognizedV2Residual, PrepareRoot preserves them!
        string residDir = Path.Combine(root, "residual-v2");
        Directory.CreateDirectory(residDir);
        string pluginUpdates = Path.Combine(residDir, "plugin-updates.json");
        File.WriteAllText(pluginUpdates, "{}");
        File.WriteAllText(Path.Combine(residDir, "plugin-updates.json.bak"), "{}");
        var residEval = BasePathSafetyValidator.Assess(residDir);
        Assert.Equal(BasePathSafetyStatus.RecognizedV2Residual, residEval.Status);
        Assert.False(residEval.IsSafeForAutomaticWrite);
        Assert.True(residEval.CanPrepareWithUserConsent);

        var inst = new Installation(residDir);
        inst.PrepareRoot();
        Assert.True(File.Exists(pluginUpdates)); // preserved!
        var confirmedEval = inst.AssessSafety();
        Assert.Equal(BasePathSafetyStatus.ConfirmedV2, confirmedEval.Status);
        Assert.True(confirmedEval.IsSafeForAutomaticWrite);

        // 4. Unknown files -> UncertainOwnership with exact names listed, PrepareRoot throws and deletes NOTHING
        string unknownDir = Path.Combine(root, "unknown-base");
        Directory.CreateDirectory(unknownDir);
        string secretFile = Path.Combine(unknownDir, "minha-pasta.txt");
        File.WriteAllText(secretFile, "preservar");
        var unkEval = BasePathSafetyValidator.Assess(unknownDir);
        Assert.Equal(BasePathSafetyStatus.UncertainOwnership, unkEval.Status);
        Assert.False(unkEval.IsSafeForAutomaticWrite);
        Assert.False(unkEval.CanPrepareWithUserConsent);
        Assert.Contains("minha-pasta.txt", unkEval.UnknownEntries);

        var unkInst = new Installation(unknownDir);
        Assert.Throws<IOException>(() => unkInst.PrepareRoot());
        Assert.True(File.Exists(secretFile));

        // 5. Invalid path (relative/UNC)
        Assert.Equal(BasePathSafetyStatus.InvalidPath, BasePathSafetyValidator.Assess("rel/path").Status);
        Assert.Equal(BasePathSafetyStatus.InvalidPath, BasePathSafetyValidator.Assess(@"\\server\share\cs2").Status);
    }

    [Fact]
    public async Task AppInstallationValidator_ClassifiesEmpty_Residual_Unknown_AndIncomplete()
    {
        // V1 blocked
        Assert.Equal(AppInstallDirStatus.BlockedV1Path, AppInstallationValidator.InspectDirectory(@"C:\CS2Manager").Status);

        // Empty
        string emptyDir = Path.Combine(root, "app-empty");
        Directory.CreateDirectory(emptyDir);
        Assert.Equal(AppInstallDirStatus.EmptyOrNew, AppInstallationValidator.InspectDirectory(emptyDir).Status);

        // Residual V2 files only (e.g., after uninstall with .updater and current-version.json)
        string residDir = Path.Combine(root, "app-resid");
        Directory.CreateDirectory(Path.Combine(residDir, ".updater", "staging"));
        File.WriteAllText(Path.Combine(residDir, "current-version.json"), "{}");
        File.WriteAllText(Path.Combine(residDir, "leftover.tmp"), "tmp");
        var resid = AppInstallationValidator.InspectDirectory(residDir);
        Assert.Equal(AppInstallDirStatus.ResidualV2FilesOnly, resid.Status);
        AppInstallationValidator.CleanSafeV2Residuals(residDir);
        Assert.False(File.Exists(Path.Combine(residDir, "leftover.tmp")));
        Assert.False(Directory.Exists(Path.Combine(residDir, ".updater", "staging")));

        // Unknown file blocks installation and lists exact entry
        string unkDir = Path.Combine(root, "app-unk");
        Directory.CreateDirectory(unkDir);
        string userFile = Path.Combine(unkDir, "notas-pessoais.docx");
        File.WriteAllText(userFile, "nao apagar");
        var unk = AppInstallationValidator.InspectDirectory(unkDir);
        Assert.Equal(AppInstallDirStatus.BlockedUnknownFiles, unk.Status);
        Assert.Contains("notas-pessoais.docx", unk.UnknownEntries);
        Assert.True(File.Exists(userFile));

        // Incomplete V2 install (only manifest + missing Worker/Updater)
        string incDir = Path.Combine(root, "app-inc");
        Directory.CreateDirectory(incDir);
        await AppInstallationValidator.WriteManifestAsync(incDir, "2.2.2", "2.2.2.0");
        File.WriteAllBytes(Path.Combine(incDir, "CS2Servers.Desktop.exe"), [1, 2, 3]);
        var inc = AppInstallationValidator.InspectDirectory(incDir);
        Assert.Equal(AppInstallDirStatus.IncompleteV2Installation, inc.Status);
        Assert.Contains("CS2Servers.Worker.exe", inc.MissingExecutables);
        Assert.Contains("CS2Servers.Updater.exe", inc.MissingExecutables);
    }

    [Fact]
    public async Task WindowsAutostartManager_DetectsStalePathAndDuplicates_AndReconcilesToCurrentExe()
    {
        if (!OperatingSystem.IsWindows()) return;

        string profDir = Path.Combine(root, "autostart-prof");
        string newInstall = Path.Combine(root, "new-install");
        Directory.CreateDirectory(profDir);
        Directory.CreateDirectory(newInstall);
        string newWorkerExe = Path.Combine(newInstall, "CS2Servers.Worker.exe");
        await File.WriteAllBytesAsync(newWorkerExe, [1, 2, 3]);

        var runner = new FakeRegRunner();
        runner.Entries[WindowsAutostartManager.DefaultTaskName] = @"""C:\OldPath\CS2Servers.Worker.exe"" --watchdog --data-dir """ + profDir + "\"";
        runner.Entries["CS2ServersV2_Worker_Duplicate"] = @"""C:\AnotherOld\CS2Servers.Worker.exe"" --watchdog";

        var mgr = new WindowsAutostartManager(runner);
        var before = await mgr.InspectAsync(newWorkerExe);
        Assert.True(before.IsEnabled);
        Assert.False(before.PointsToCurrentExecutable);
        Assert.Contains("CS2ServersV2_Worker_Duplicate", before.DuplicateEntryNames);

        var reconciled = await mgr.ReconcileExecutablePathAsync(newWorkerExe, profDir, shouldBeEnabled: true);
        Assert.True(reconciled.IsEnabled);

        var after = await mgr.InspectAsync(newWorkerExe);
        Assert.True(after.IsEnabled);
        Assert.True(after.PointsToCurrentExecutable);
        Assert.Empty(after.DuplicateEntryNames);
        Assert.Contains(newWorkerExe, after.RegisteredCommand);
    }

    [Fact]
    public async Task InstallationInspectAsync_NeverMarksV1PathAsVerified()
    {
        var inst = new Installation(@"C:\CS2Manager\servidor");
        var inspection = await inst.InspectAsync();
        Assert.False(inspection.IsBaseVerified);
    }
}
