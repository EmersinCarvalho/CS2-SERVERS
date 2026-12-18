using System.Security.Cryptography;
using System.Text;
using CS2Servers.Contracts;

namespace CS2Servers.Core.SelfUpdate;

public enum KeyRotationState
{
    Active,
    Transition,
    Revoked
}

public sealed record TrustedPublicKeyEntry(
    string KeyId,
    string Algorithm,
    string PublicKeySpkiBase64,
    KeyRotationState State,
    DateTimeOffset? NotBeforeUtc = null,
    DateTimeOffset? ExpiresUtc = null,
    bool IsTestKey = false);

public sealed record SignatureVerificationResult(
    SignatureStatus Status,
    string Message,
    TrustedPublicKeyEntry? MatchedKey = null);

public sealed class TrustedPublicKeyRing
{
    public TrustedPublicKeyRing(
        IReadOnlyList<TrustedPublicKeyEntry> entries,
        bool allowTestKeys = false,
        bool isProductionChannelConfigured = false)
    {
        Entries = entries ?? [];
        AllowTestKeys = allowTestKeys;
        IsProductionChannelConfigured = isProductionChannelConfigured;
    }

    public IReadOnlyList<TrustedPublicKeyEntry> Entries { get; }
    public bool AllowTestKeys { get; }
    public bool IsProductionChannelConfigured { get; }

    /// <summary>
    /// Production default key ring has ZERO test keys and marks the production channel
    /// unconfigured until an official offline release public key is provisioned.
    /// </summary>
    public static TrustedPublicKeyRing ProductionDefault() =>
        new([], allowTestKeys: false, isProductionChannelConfigured: false);

    public TrustedPublicKeyEntry? FindByKeyId(string keyId) =>
        Entries.FirstOrDefault(e => string.Equals(e.KeyId, keyId, StringComparison.Ordinal));
}

public static class ManifestSignatureService
{
    public const string SupportedAlgorithm = "ECDSA-P256-SHA256";

    public static string BuildCanonicalPayload(SelfUpdateManifest m)
    {
        string normalizedNotes = (m.ReleaseNotes ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return string.Join('\n',
        [
            "CS2SERVERSV2-MANIFEST-V1",
            $"schema={m.ManifestSchemaVersion}",
            $"product={m.ProductId}",
            $"version={m.Version}",
            $"channel={m.Channel}",
            $"published={m.PublishedAtUtc.UtcDateTime:O}",
            $"platform={m.Platform}",
            $"arch={m.Architecture}",
            $"url={m.PackageUrl}",
            $"size={m.PackageSizeBytes}",
            $"sha256={m.Sha256.Trim().ToLowerInvariant()}",
            $"ipc={m.IpcProtocolVersion}",
            $"dataSchema={m.DataSchemaVersion}",
            $"minCompat={m.MinCompatibleVersion}",
            $"requiresStop={(m.RequiresServerStop ? "true" : "false")}",
            $"irreversible={(m.IrreversibleDataMigration ? "true" : "false")}",
            $"notes={Convert.ToBase64String(Encoding.UTF8.GetBytes(normalizedNotes))}"
        ]);
    }

    public static SignatureVerificationResult Verify(
        SelfUpdateManifest manifest,
        TrustedPublicKeyRing keyRing,
        DateTimeOffset? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(keyRing);

        if (keyRing.Entries.Count == 0)
        {
            return new SignatureVerificationResult(
                SignatureStatus.ChannelNotConfigured,
                "Nenhum canal oficial autenticado configurado (sem chave pública de produção aprovisionada).");
        }

        if (manifest.Signature is null ||
            string.IsNullOrWhiteSpace(manifest.Signature.SignatureBase64) ||
            string.IsNullOrWhiteSpace(manifest.Signature.KeyId))
        {
            return new SignatureVerificationResult(
                SignatureStatus.MissingSignature,
                "O manifesto de atualização não contém assinatura criptográfica.");
        }

        if (!string.Equals(manifest.Signature.Algorithm, SupportedAlgorithm, StringComparison.OrdinalIgnoreCase))
        {
            return new SignatureVerificationResult(
                SignatureStatus.InvalidSignature,
                $"Algoritmo de assinatura não suportado: '{manifest.Signature.Algorithm}'.");
        }

        var key = keyRing.FindByKeyId(manifest.Signature.KeyId);
        if (key is null)
        {
            return new SignatureVerificationResult(
                SignatureStatus.UntrustedKey,
                $"Chave '{manifest.Signature.KeyId}' não pertence ao anel de confiança.");
        }

        if (key.IsTestKey && !keyRing.AllowTestKeys)
        {
            return new SignatureVerificationResult(
                SignatureStatus.UntrustedKey,
                "Chaves de teste são estritamente rejeitadas em modo de produção.");
        }

        if (key.State == KeyRotationState.Revoked)
        {
            return new SignatureVerificationResult(
                SignatureStatus.UntrustedKey,
                $"Chave '{key.KeyId}' foi revogada.");
        }

        DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
        if (key.NotBeforeUtc.HasValue && now < key.NotBeforeUtc.Value)
            return new SignatureVerificationResult(SignatureStatus.UntrustedKey, $"Chave '{key.KeyId}' ainda não está ativa.");
        if (key.ExpiresUtc.HasValue && now > key.ExpiresUtc.Value)
            return new SignatureVerificationResult(SignatureStatus.UntrustedKey, $"Chave '{key.KeyId}' expirou.");

        try
        {
            byte[] spki = Convert.FromBase64String(key.PublicKeySpkiBase64);
            byte[] sigBytes = Convert.FromBase64String(manifest.Signature.SignatureBase64);
            byte[] payload = Encoding.UTF8.GetBytes(BuildCanonicalPayload(manifest));

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
            bool valid = ecdsa.VerifyData(payload, sigBytes, HashAlgorithmName.SHA256);

            return valid
                ? new SignatureVerificationResult(SignatureStatus.Valid, $"Assinatura validada ({key.KeyId}, {SupportedAlgorithm}).", key)
                : new SignatureVerificationResult(SignatureStatus.InvalidSignature, "Assinatura criptográfica inválida ou manifesto adulterado.", key);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return new SignatureVerificationResult(SignatureStatus.InvalidSignature, $"Erro ao validar assinatura: {ex.Message}");
        }
    }

    public static (TrustedPublicKeyEntry PublicKey, string PrivateKeyPkcs8Base64) CreateEphemeralTestKeyPair(
        string keyId,
        KeyRotationState state = KeyRotationState.Active)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string spki = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());
        string pkcs8 = Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey());
        var pub = new TrustedPublicKeyEntry(keyId, SupportedAlgorithm, spki, state, IsTestKey: true);
        return (pub, pkcs8);
    }

    public static SelfUpdateManifest SignManifest(
        SelfUpdateManifest manifest,
        string keyId,
        string privateKeyPkcs8Base64)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKeyPkcs8Base64), out _);
        byte[] payload = Encoding.UTF8.GetBytes(BuildCanonicalPayload(manifest));
        byte[] sig = ecdsa.SignData(payload, HashAlgorithmName.SHA256);
        return manifest with
        {
            Signature = new SelfUpdateSignatureInfo(SupportedAlgorithm, keyId, Convert.ToBase64String(sig))
        };
    }
}
