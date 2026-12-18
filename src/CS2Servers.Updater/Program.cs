using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.SelfUpdate;

namespace CS2Servers.Updater;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine($"CS2 Servers V2 Updater v{AppMetadata.Version}");
            return 0;
        }

        string verb = args[0].ToLowerInvariant();
        string? explicitDataDir = GetArg(args, "--data-dir");
        if (!string.IsNullOrWhiteSpace(explicitDataDir))
            Environment.SetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR", explicitDataDir);

        string profileDir = AppMetadata.GetProfileDirectory();
        string installDir = Path.GetFullPath(GetArg(args, "--install-dir") ?? AppContext.BaseDirectory);
        string? manifestUrl = GetArg(args, "--manifest-url");
        string? testKeyFile = GetArg(args, "--test-key-file");
        bool allowLoopback = args.Any(a => a.Equals("--allow-loopback", StringComparison.OrdinalIgnoreCase));
        bool isShadowRunner = args.Any(a => a.Equals("--shadow-runner", StringComparison.OrdinalIgnoreCase));
        bool skipVersionCheck = args.Any(a => a.Equals("--skip-version-check", StringComparison.OrdinalIgnoreCase));
        int? waitParentPid = int.TryParse(GetArg(args, "--wait-parent-pid"), out int wp) ? wp : null;
        string? resultFile = GetArg(args, "--result-file");
        int validateTimeoutSec = int.TryParse(GetArg(args, "--validate-timeout-sec"), out int vt) ? Math.Clamp(vt, 3, 120) : 20;

        if (waitParentPid.HasValue)
            await WaitForParentExitAsync(waitParentPid.Value);

        var stateStore = new SelfUpdateStateStore(profileDir);
        var settingsStore = new SelfUpdateSettingsStore(profileDir);

        try
        {
            switch (verb)
            {
                case "status":
                {
                    var curVer = SelfUpdateStateStore.TryReadInstallVersion(installDir)?.Version ?? AppMetadata.Version;
                    var state = await stateStore.LoadAsync(curVer, installDir);
                    Console.WriteLine(JsonSerializer.Serialize(state, JsonOptions));
                    return 0;
                }

                case "check":
                case "prepare":
                case "apply":
                {
                    if (verb == "apply" && !isShadowRunner && SelfUpdateApplier.IsRunningInsideInstallDir(installDir))
                    {
                        string shadowExe = SelfUpdateApplier.StageShadowRunnerCopy(installDir, Guid.NewGuid().ToString("N")[..8]);
                        int shadowPid = LaunchDetachedShadowRunner(shadowExe, args);
                        Console.WriteLine(JsonSerializer.Serialize(new { HandedOffToShadowRunner = true, ShadowPid = shadowPid, ShadowExe = shadowExe }, JsonOptions));
                        return 0;
                    }

                    var keyRing = LoadKeyRing(testKeyFile);
                    var settings = await settingsStore.LoadAsync();
                    string url = manifestUrl ?? settings.ConfiguredChannelUrl
                        ?? throw new InvalidOperationException("Nenhum URL oficial de canal de atualizações configurado.");

                    PreparedSelfUpdatePlan plan;
                    string installedVer = SelfUpdateStateStore.TryReadInstallVersion(installDir)?.Version ?? AppMetadata.Version;

                    using (UpdaterSingleInstanceGuard.Acquire(profileDir, installDir))
                    {
                        using var http = CreateHttpClient();
                        var preparer = new SelfUpdatePackagePreparer(http);

                        var check = await preparer.CheckManifestAsync(url, installedVer, settings.Channel, keyRing, settings, allowLoopback);
                        await settingsStore.UpdateCheckMetadataAsync(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(settings.CheckIntervalHours), check.ETag);

                        if (check.FromNotModifiedCache && verb == "check")
                        {
                            Console.WriteLine("Sem alterações (HTTP 304 Not Modified).");
                            return 0;
                        }

                        if (check.Validation is { IsValid: false })
                        {
                            Console.Error.WriteLine(check.Validation.Summary);
                            return 2;
                        }

                        if (verb == "check")
                        {
                            Console.WriteLine($"Atualização disponível: {check.Manifest!.Version}");
                            return 0;
                        }

                        var manifest = check.Manifest ?? throw new InvalidOperationException("Manifesto indisponível.");
                        plan = await preparer.PrepareAsync(
                            manifest,
                            installedVer,
                            installDir,
                            profileDir,
                            settings.Channel,
                            keyRing,
                            settings.QuarantinedVersions,
                            allowLoopback);

                        await stateStore.SaveAsync(new SelfUpdateStateRecord(
                            plan.RunId,
                            SelfUpdateOperationState.Prepared,
                            installedVer,
                            plan.Manifest.Version,
                            installDir,
                            plan.StagingDirectory,
                            plan.ExtractedDirectory,
                            null,
                            null,
                            null,
                            plan.Manifest.RequiresServerStop,
                            false,
                            SignatureStatus.Valid,
                            $"Pacote {plan.Manifest.Version} validado e preparado.",
                            null,
                            plan.Manifest,
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow));

                        if (verb == "prepare")
                        {
                            Console.WriteLine($"Pacote preparado em '{plan.StagingDirectory}' (SHA-256={plan.VerifiedSha256}).");
                            return 0;
                        }
                    }

                    var applier = new SelfUpdateApplier(
                        profileDir,
                        installDir,
                        validationTimeout: TimeSpan.FromSeconds(validateTimeoutSec),
                        verifyExactWorkerVersion: !skipVersionCheck);

                    var result = await applier.ApplyPreparedAsync(plan, installedVer, bypassShadowRunner: true);
                    string json = JsonSerializer.Serialize(result, JsonOptions);
                    await WriteResultFileIfRequestedAsync(resultFile, json);
                    Console.WriteLine(json);
                    return result.FinalState == SelfUpdateOperationState.Completed ? 0 : 3;
                }

                case "rollback":
                {
                    if (!isShadowRunner && SelfUpdateApplier.IsRunningInsideInstallDir(installDir))
                    {
                        string shadowExe = SelfUpdateApplier.StageShadowRunnerCopy(installDir, Guid.NewGuid().ToString("N")[..8]);
                        int shadowPid = LaunchDetachedShadowRunner(shadowExe, args);
                        Console.WriteLine(JsonSerializer.Serialize(new { HandedOffToShadowRunner = true, ShadowPid = shadowPid, ShadowExe = shadowExe }, JsonOptions));
                        return 0;
                    }

                    var applier = new SelfUpdateApplier(
                        profileDir,
                        installDir,
                        validationTimeout: TimeSpan.FromSeconds(validateTimeoutSec),
                        verifyExactWorkerVersion: !skipVersionCheck);
                    var res = await applier.RollbackManualAsync();
                    string json = JsonSerializer.Serialize(res, JsonOptions);
                    await WriteResultFileIfRequestedAsync(resultFile, json);
                    Console.WriteLine(json);
                    return res.FinalState == SelfUpdateOperationState.RolledBack ? 0 : 4;
                }

                case "recover":
                {
                    var applier = new SelfUpdateApplier(
                        profileDir,
                        installDir,
                        validationTimeout: TimeSpan.FromSeconds(validateTimeoutSec),
                        verifyExactWorkerVersion: !skipVersionCheck);
                    var res = await applier.RecoverInterruptedAsync();
                    string json = JsonSerializer.Serialize(res, JsonOptions);
                    await WriteResultFileIfRequestedAsync(resultFile, json);
                    Console.WriteLine(json);
                    return res.FinalState == SelfUpdateOperationState.RecoveryRequired ? 5 : 0;
                }

                default:
                    Console.Error.WriteLine($"Comando desconhecido: '{verb}'.");
                    return 1;
            }
        }
        catch (Exception ex)
        {
            stateStore.Log("ERROR", verb, ex.Message);
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static TrustedPublicKeyRing LoadKeyRing(string? testKeyFile)
    {
        if (string.IsNullOrWhiteSpace(testKeyFile))
            return TrustedPublicKeyRing.ProductionDefault();

        if (!File.Exists(testKeyFile))
            throw new FileNotFoundException("Ficheiro de chave de teste não encontrado.", testKeyFile);

        var entries = JsonSerializer.Deserialize<TrustedPublicKeyEntry[]>(File.ReadAllText(testKeyFile), JsonOptions) ?? [];
        return new TrustedPublicKeyRing(entries, allowTestKeys: true, isProductionChannelConfigured: false);
    }

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"CS2ServersV2-Updater/{AppMetadata.Version}");
        return http;
    }

    private static int LaunchDetachedShadowRunner(string shadowExe, string[] originalArgs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = shadowExe,
            WorkingDirectory = Path.GetDirectoryName(shadowExe)!,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (string a in originalArgs)
            psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--shadow-runner");
        psi.ArgumentList.Add("--wait-parent-pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());

        var child = Process.Start(psi) ?? throw new IOException("Falha ao iniciar shadow runner.");
        return child.Id;
    }

    private static async Task WaitForParentExitAsync(int parentPid)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var p = Process.GetProcessById(parentPid);
                if (p.HasExited)
                    break;
            }
            catch
            {
                break;
            }
            await Task.Delay(100);
        }
        await Task.Delay(150);
    }

    private static async Task WriteResultFileIfRequestedAsync(string? resultFile, string json)
    {
        if (string.IsNullOrWhiteSpace(resultFile))
            return;
        string full = Path.GetFullPath(resultFile);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string tmp = full + ".tmp";
        await File.WriteAllTextAsync(tmp, json);
        File.Move(tmp, full, overwrite: true);
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
