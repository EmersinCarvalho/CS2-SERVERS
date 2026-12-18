using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.SelfUpdate;
using Xunit;

namespace CS2Servers.Updater.Tests;

public sealed class Stage166BUpdaterFoundationTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage166b-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(handler(request));
        }
    }

    private static byte[] BuildZip(params (string EntryName, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var s = entry.Open();
                s.Write(data, 0, data.Length);
            }
        }
        return ms.ToArray();
    }

    private static SelfUpdateManifest CreateSignedManifest(
        string version,
        string url,
        byte[] pkgBytes,
        TrustedPublicKeyEntry pub,
        string priv)
    {
        string sha = Convert.ToHexStringLower(SHA256.HashData(pkgBytes));
        var raw = new SelfUpdateManifest(
            SelfUpdateManifestValidator.ExpectedProductId,
            SelfUpdateManifestValidator.CurrentManifestSchemaVersion,
            version,
            UpdateChannel.Preview,
            DateTimeOffset.UtcNow,
            "win",
            "x64",
            url,
            pkgBytes.Length,
            sha,
            IpcProtocol.CurrentVersion,
            SelfUpdateManifestValidator.CurrentDataSchemaVersion,
            "2.0.0",
            false,
            false,
            "Release lab",
            null);
        return ManifestSignatureService.SignManifest(raw, pub.KeyId, priv);
    }

    [Fact]
    public async Task Preparer_SupportsETag304_ValidDownload_HashAndStructureValidation()
    {
        string profDir = Path.Combine(root, "prof");
        string instDir = Path.Combine(root, "install");
        Directory.CreateDirectory(profDir);
        Directory.CreateDirectory(instDir);

        byte[] goodZip = BuildZip(
            ("CS2Servers.Worker.exe", [1, 2, 3, 4]),
            ("CS2Servers.Desktop.exe", [5, 6, 7, 8]));

        var (pub, priv) = ManifestSignatureService.CreateEphemeralTestKeyPair("k-prep");
        var ring = new TrustedPublicKeyRing([pub], allowTestKeys: true);
        const string manifestUrl = "http://127.0.0.1:59001/manifest.json";
        const string pkgUrl = "http://127.0.0.1:59001/package.zip";
        var signed = CreateSignedManifest("2.2.0-lab.2", pkgUrl, goodZip, pub, priv);
        string manifestJson = JsonSerializer.Serialize(signed, JsonOptions);

        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            if (req.RequestUri!.ToString() == manifestUrl)
            {
                if (req.Headers.IfNoneMatch.Any(e => e.Tag == "\"etag-v2\""))
                    return new HttpResponseMessage(HttpStatusCode.NotModified);

                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                };
                resp.Headers.ETag = new EntityTagHeaderValue("\"etag-v2\"");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(goodZip) { Headers = { ContentLength = goodZip.Length } }
            };
        }));

        var preparer = new SelfUpdatePackagePreparer(http, _ => 2L * 1024 * 1024 * 1024);
        var settings = SelfUpdateSettingsStore.CreateDefaults() with { Channel = UpdateChannel.Preview };

        var check1 = await preparer.CheckManifestAsync(manifestUrl, "2.1.0", UpdateChannel.Preview, ring, settings, allowLoopbackTestChannel: true);
        Assert.False(check1.FromNotModifiedCache);
        Assert.True(check1.Validation!.IsValid);
        Assert.Equal("\"etag-v2\"", check1.ETag);

        var check304 = await preparer.CheckManifestAsync(manifestUrl, "2.1.0", UpdateChannel.Preview, ring, settings with { CachedETag = "\"etag-v2\"" }, allowLoopbackTestChannel: true);
        Assert.True(check304.FromNotModifiedCache);

        double lastProgress = 0;
        var prog = new Progress<double>(p => lastProgress = p);
        var plan = await preparer.PrepareAsync(signed, "2.1.0", instDir, profDir, UpdateChannel.Preview, ring, allowLoopbackTestChannel: true, progressPercent: prog);
        await Task.Delay(50);
        Assert.True(File.Exists(Path.Combine(plan.ExtractedDirectory, "CS2Servers.Worker.exe")));
        Assert.True(File.Exists(Path.Combine(plan.ExtractedDirectory, "CS2Servers.Desktop.exe")));
        Assert.Equal(100.0, lastProgress);
    }

    [Fact]
    public async Task Preparer_RejectsHashMismatch_LowDiskSpace_ZipSlip_MissingBinaries_AndCleansPartFiles()
    {
        string profDir = Path.Combine(root, "prof-sec");
        string instDir = Path.Combine(root, "install-sec");
        Directory.CreateDirectory(profDir);
        Directory.CreateDirectory(instDir);

        var (pub, priv) = ManifestSignatureService.CreateEphemeralTestKeyPair("k-sec");
        var ring = new TrustedPublicKeyRing([pub], allowTestKeys: true);

        byte[] goodZip = BuildZip(("CS2Servers.Worker.exe", [1]), ("CS2Servers.Desktop.exe", [2]));
        var manifest = CreateSignedManifest("2.2.0-lab.2", "http://127.0.0.1:59002/pkg.zip", goodZip, pub, priv);

        // 1. Insufficient disk space
        using (var httpOk = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(goodZip) })))
        {
            var lowDisk = new SelfUpdatePackagePreparer(httpOk, _ => 10L * 1024 * 1024);
            await Assert.ThrowsAsync<IOException>(() =>
                lowDisk.PrepareAsync(manifest, "2.1.0", instDir, profDir, UpdateChannel.Preview, ring, allowLoopbackTestChannel: true));
        }

        // 2. Hash mismatch (server returns different bytes of same length) -> cleans .part file
        byte[] corrupted = new byte[goodZip.Length];
        goodZip.CopyTo(corrupted, 0);
        corrupted[^1] ^= 0xFF;
        using (var httpBadHash = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(corrupted) })))
        {
            var prep = new SelfUpdatePackagePreparer(httpBadHash, _ => 2L * 1024 * 1024 * 1024);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                prep.PrepareAsync(manifest, "2.1.0", instDir, profDir, UpdateChannel.Preview, ring, allowLoopbackTestChannel: true));
            Assert.Empty(Directory.EnumerateFiles(profDir, "*.part", SearchOption.AllDirectories));
        }

        // 3. Zip Slip traversal payload (even if properly signed!)
        byte[] zipSlip = BuildZip(("../escaped.dll", [1, 2, 3]), ("CS2Servers.Worker.exe", [1]), ("CS2Servers.Desktop.exe", [2]));
        var zipSlipManifest = CreateSignedManifest("2.2.0-lab.3", "http://127.0.0.1:59002/slip.zip", zipSlip, pub, priv);
        using (var httpSlip = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipSlip) })))
        {
            var prep = new SelfUpdatePackagePreparer(httpSlip, _ => 2L * 1024 * 1024 * 1024);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                prep.PrepareAsync(zipSlipManifest, "2.1.0", instDir, profDir, UpdateChannel.Preview, ring, allowLoopbackTestChannel: true));
            Assert.False(File.Exists(Path.Combine(profDir, "staging", "self-update", "2.2.0-lab.3", "escaped.dll")));
        }

        // 4. Missing required binaries in ZIP structure
        byte[] incompleteZip = BuildZip(("README.txt", [1, 2, 3]));
        var incompleteManifest = CreateSignedManifest("2.2.0-lab.4", "http://127.0.0.1:59002/inc.zip", incompleteZip, pub, priv);
        using (var httpInc = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(incompleteZip) })))
        {
            var prep = new SelfUpdatePackagePreparer(httpInc, _ => 2L * 1024 * 1024 * 1024);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                prep.PrepareAsync(incompleteManifest, "2.1.0", instDir, profDir, UpdateChannel.Preview, ring, allowLoopbackTestChannel: true));
        }
    }

    [Fact]
    public async Task StateStore_RecoversFromBakCorruption_AndGuardBlocksConcurrentUpdaters()
    {
        string profDir = Path.Combine(root, "state-guard");
        string instDir = Path.Combine(root, "inst-guard");
        Directory.CreateDirectory(profDir);
        Directory.CreateDirectory(instDir);

        var store = new SelfUpdateStateStore(profDir);
        var s1 = SelfUpdateStateRecord.CreateIdle("2.1.0", instDir, DateTimeOffset.UtcNow) with
        {
            ActiveRunId = "run01",
            State = SelfUpdateOperationState.Prepared,
            TargetVersion = "2.2.0-lab.2"
        };
        await store.SaveAsync(s1);
        await store.SaveAsync(s1 with { PhaseMessage = "Segunda gravação" });
        await File.WriteAllTextAsync(store.StatePath, "{corrupt json!!!");

        var recovered = await store.LoadAsync("2.1.0", instDir);
        Assert.Equal("run01", recovered.ActiveRunId);
        Assert.Equal(SelfUpdateOperationState.Prepared, recovered.State);

        using var guard1 = UpdaterSingleInstanceGuard.Acquire(profDir, instDir, "2.2.0-lab.2");
        Assert.True(File.Exists(UpdaterSingleInstanceGuard.GetLockPath(profDir)));
        Assert.Throws<IOException>(() => UpdaterSingleInstanceGuard.Acquire(profDir, instDir, "2.2.0-lab.2"));
    }
}
