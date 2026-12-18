using System.Security.Cryptography;
using System.Text;
using CS2Servers.Contracts;
using CS2Servers.Core.SelfUpdate;

namespace CS2Servers.Core.Tests;

public sealed class Stage166ASecurityTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage166a-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset now = initialUtc;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
    }

    private static SelfUpdateManifest BuildSampleManifest(
        string version = "2.2.0",
        UpdateChannel channel = UpdateChannel.Stable,
        string url = "https://github.com/example/cs2-servers/releases/download/v2.2.0/pkg.zip")
    {
        string fakeHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("package-" + version)));
        return new SelfUpdateManifest(
            SelfUpdateManifestValidator.ExpectedProductId,
            SelfUpdateManifestValidator.CurrentManifestSchemaVersion,
            version,
            channel,
            DateTimeOffset.UtcNow,
            "win",
            "x64",
            url,
            1024 * 1024,
            fakeHash,
            IpcProtocol.CurrentVersion,
            SelfUpdateManifestValidator.CurrentDataSchemaVersion,
            "2.0.0",
            RequiresServerStop: false,
            IrreversibleDataMigration: false,
            ReleaseNotes: "Melhorias de segurança e Worker 24/7.",
            Signature: null);
    }

    [Fact]
    public void ManifestSignature_AcceptsValidEcdsaP256_AndRejectsTamperingAndRevokedOrTestKeysInProduction()
    {
        var (pub1, priv1) = ManifestSignatureService.CreateEphemeralTestKeyPair("key-2026-01");
        var (pubRevoked, privRevoked) = ManifestSignatureService.CreateEphemeralTestKeyPair("key-revoked", KeyRotationState.Revoked);
        var (pubUnknown, privUnknown) = ManifestSignatureService.CreateEphemeralTestKeyPair("key-unknown");

        var testRing = new TrustedPublicKeyRing([pub1, pubRevoked], allowTestKeys: true, isProductionChannelConfigured: false);

        var signed = ManifestSignatureService.SignManifest(BuildSampleManifest(), pub1.KeyId, priv1);
        Assert.Equal(SignatureStatus.Valid, ManifestSignatureService.Verify(signed, testRing).Status);

        // Tamper 1 security-critical field after signing -> InvalidSignature
        var tamperedUrl = signed with { PackageUrl = "https://evil.example.com/payload.zip" };
        Assert.Equal(SignatureStatus.InvalidSignature, ManifestSignatureService.Verify(tamperedUrl, testRing).Status);

        var tamperedVersion = signed with { Version = "9.9.9" };
        Assert.Equal(SignatureStatus.InvalidSignature, ManifestSignatureService.Verify(tamperedVersion, testRing).Status);

        // Revoked key -> UntrustedKey
        var revokedSigned = ManifestSignatureService.SignManifest(BuildSampleManifest(), pubRevoked.KeyId, privRevoked);
        Assert.Equal(SignatureStatus.UntrustedKey, ManifestSignatureService.Verify(revokedSigned, testRing).Status);

        // Unknown key -> UntrustedKey
        var unknownSigned = ManifestSignatureService.SignManifest(BuildSampleManifest(), pubUnknown.KeyId, privUnknown);
        Assert.Equal(SignatureStatus.UntrustedKey, ManifestSignatureService.Verify(unknownSigned, testRing).Status);

        // Production default key ring has zero keys -> ChannelNotConfigured
        var prodDefault = TrustedPublicKeyRing.ProductionDefault();
        Assert.False(prodDefault.IsProductionChannelConfigured);
        Assert.Equal(SignatureStatus.ChannelNotConfigured, ManifestSignatureService.Verify(signed, prodDefault).Status);

        // Production ring even if passed a key flagged IsTestKey=true -> MUST reject test keys!
        var prodWithTestKey = new TrustedPublicKeyRing([pub1], allowTestKeys: false, isProductionChannelConfigured: false);
        Assert.Equal(SignatureStatus.UntrustedKey, ManifestSignatureService.Verify(signed, prodWithTestKey).Status);
    }

    [Fact]
    public void KeyRotation_SupportsTransitionKeyAndNewActiveKeySimultaneously()
    {
        var (kOld, privOld) = ManifestSignatureService.CreateEphemeralTestKeyPair("rot-k1", KeyRotationState.Transition);
        var (kNew, privNew) = ManifestSignatureService.CreateEphemeralTestKeyPair("rot-k2", KeyRotationState.Active);
        var ring = new TrustedPublicKeyRing([kOld, kNew], allowTestKeys: true);

        var m1 = ManifestSignatureService.SignManifest(BuildSampleManifest("2.2.0"), kOld.KeyId, privOld);
        var m2 = ManifestSignatureService.SignManifest(BuildSampleManifest("2.2.1"), kNew.KeyId, privNew);

        Assert.Equal(SignatureStatus.Valid, ManifestSignatureService.Verify(m1, ring).Status);
        Assert.Equal(SignatureStatus.Valid, ManifestSignatureService.Verify(m2, ring).Status);
    }

    [Fact]
    public void ManifestValidator_EnforcesSemVerChannelAntiDowngradeHostAndCompatibility()
    {
        Assert.True(SelfUpdateManifestValidator.CompareVersions("2.2.0-lab.2", "2.2.0-lab.1") > 0);
        Assert.True(SelfUpdateManifestValidator.CompareVersions("2.2.0", "2.2.0-lab.9") > 0);
        Assert.True(SelfUpdateManifestValidator.CompareVersions("2.10.0", "2.2.0") > 0);

        var (pub, priv) = ManifestSignatureService.CreateEphemeralTestKeyPair("lab-key");
        var ring = new TrustedPublicKeyRing([pub], allowTestKeys: true);

        // Preview blocked on Stable channel
        var previewManifest = ManifestSignatureService.SignManifest(
            BuildSampleManifest("2.2.0-preview.1", UpdateChannel.Preview),
            pub.KeyId,
            priv);
        var resStable = SelfUpdateManifestValidator.Validate(previewManifest, "2.1.0", UpdateChannel.Stable, ring);
        Assert.False(resStable.IsValid);
        Assert.True(resStable.BlockedByChannel);

        // Preview accepted on Preview channel
        var resPreview = SelfUpdateManifestValidator.Validate(previewManifest, "2.1.0", UpdateChannel.Preview, ring);
        Assert.True(resPreview.IsValid);

        // Anti-downgrade
        var older = ManifestSignatureService.SignManifest(BuildSampleManifest("2.0.5"), pub.KeyId, priv);
        Assert.False(SelfUpdateManifestValidator.Validate(older, "2.1.0", UpdateChannel.Stable, ring).IsValid);

        // Unauthorized host rejected unless loopback opt-in
        var unauthHost = ManifestSignatureService.SignManifest(
            BuildSampleManifest("2.2.0", url: "https://untrusted.invalid/pkg.zip"),
            pub.KeyId,
            priv);
        Assert.False(SelfUpdateManifestValidator.Validate(unauthHost, "2.1.0", UpdateChannel.Stable, ring).IsValid);

        // Loopback blocked without explicit opt-in, allowed with opt-in
        var loopback = ManifestSignatureService.SignManifest(
            BuildSampleManifest("2.2.0", url: "http://127.0.0.1:51234/pkg.zip"),
            pub.KeyId,
            priv);
        Assert.False(SelfUpdateManifestValidator.Validate(loopback, "2.1.0", UpdateChannel.Stable, ring, allowLoopbackTestChannel: false).IsValid);
        Assert.True(SelfUpdateManifestValidator.Validate(loopback, "2.1.0", UpdateChannel.Stable, ring, allowLoopbackTestChannel: true).IsValid);

        // Wrong architecture & quarantined & irreversible auto-install
        var arm = ManifestSignatureService.SignManifest(BuildSampleManifest() with { Architecture = "arm64" }, pub.KeyId, priv);
        Assert.False(SelfUpdateManifestValidator.Validate(arm, "2.1.0", UpdateChannel.Stable, ring).IsValid);

        var valid = ManifestSignatureService.SignManifest(BuildSampleManifest("2.2.0"), pub.KeyId, priv);
        var qRes = SelfUpdateManifestValidator.Validate(valid, "2.1.0", UpdateChannel.Stable, ring, quarantinedVersions: ["2.2.0"]);
        Assert.False(qRes.IsValid);
        Assert.True(qRes.BlockedByQuarantine);

        var irrev = ManifestSignatureService.SignManifest(BuildSampleManifest("2.2.0") with { IrreversibleDataMigration = true }, pub.KeyId, priv);
        Assert.False(SelfUpdateManifestValidator.Validate(irrev, "2.1.0", UpdateChannel.Stable, ring, isAutomaticInstall: true).IsValid);
        Assert.True(SelfUpdateManifestValidator.Validate(irrev, "2.1.0", UpdateChannel.Stable, ring, isAutomaticInstall: false).IsValid);
    }

    [Fact]
    public async Task SelfUpdateSettingsStore_BlocksAutomaticWithoutAuthenticatedChannel_AndWatchdogSuspensionExpiresSafely()
    {
        string profDir = Path.Combine(root, "prof-166a");
        var store = new SelfUpdateSettingsStore(profDir);

        var def = await store.LoadAsync();
        Assert.Equal(SelfUpdatePolicy.CheckAndNotify, def.Policy);
        Assert.Equal(UpdateChannel.Stable, def.Channel);
        Assert.Equal(6, def.CheckIntervalHours);

        // Must block Automatic when channel is NOT authenticated
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SaveAsync(def with { Policy = SelfUpdatePolicy.Automatic }, isProductionChannelAuthenticated: false));

        // Watchdog suspension lease blocks foreign owner while active, auto-expires, and releases cleanly
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var susp = new WatchdogSuspensionStore(profDir, pid => pid == 1001, clock);

        var lease = await susp.AcquireAsync(1001, "2.2.0", TimeSpan.FromMinutes(2), "Atualização em curso");
        Assert.True(await susp.IsSuspendedAsync());
        await Assert.ThrowsAsync<IOException>(() => susp.AcquireAsync(2002, "2.2.1", TimeSpan.FromMinutes(2), "Outro"));

        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.False(await susp.IsSuspendedAsync());

        // Dead owner PID automatically invalidates stale lease
        var suspDead = new WatchdogSuspensionStore(profDir, _ => false, clock);
        await suspDead.AcquireAsync(9999, "2.2.0", TimeSpan.FromMinutes(5), "Dead");
        Assert.False(await suspDead.IsSuspendedAsync());

        await susp.ReleaseAsync(lease.LeaseId, 1001);
        Assert.False(File.Exists(susp.LeasePath));
    }
}
