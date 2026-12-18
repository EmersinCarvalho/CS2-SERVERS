using System.Text.RegularExpressions;
using CS2Servers.Contracts;

namespace CS2Servers.Core.SelfUpdate;

public sealed record SemVerInfo(int Major, int Minor, int Patch, string? PreRelease) : IComparable<SemVerInfo>
{
    public bool IsPrerelease => !string.IsNullOrWhiteSpace(PreRelease);

    public int CompareTo(SemVerInfo? other)
    {
        if (other is null) return 1;
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        string[] aParts = PreRelease!.Split('.');
        string[] bParts = other.PreRelease!.Split('.');
        int count = Math.Max(aParts.Length, bParts.Length);
        for (int i = 0; i < count; i++)
        {
            if (i >= aParts.Length) return -1;
            if (i >= bParts.Length) return 1;

            bool aNum = int.TryParse(aParts[i], out int ai);
            bool bNum = int.TryParse(bParts[i], out int bi);
            if (aNum && bNum)
            {
                int nc = ai.CompareTo(bi);
                if (nc != 0) return nc;
            }
            else if (aNum != bNum)
            {
                return aNum ? -1 : 1;
            }
            else
            {
                int sc = string.Compare(aParts[i], bParts[i], StringComparison.OrdinalIgnoreCase);
                if (sc != 0) return sc;
            }
        }
        return 0;
    }
}

public sealed record ManifestValidationResult(
    bool IsValid,
    bool IsNewerThanInstalled,
    bool BlockedByChannel,
    bool BlockedByQuarantine,
    string Summary,
    SignatureVerificationResult SignatureResult);

public static partial class SelfUpdateManifestValidator
{
    public const string ExpectedProductId = "CS2ServersV2";
    public const int CurrentManifestSchemaVersion = 1;
    public const int CurrentDataSchemaVersion = 1;
    public const long MaxSelfUpdatePackageBytes = 512L * 1024 * 1024;

    private static readonly HashSet<string> OfficialHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    [GeneratedRegex(@"^v?(?<maj>\d+)\.(?<min>\d+)\.(?<pat>\d+)(?:-(?<pre>[0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex SemVerRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256HexRegex();

    public static bool TryParseSemVer(string? version, out SemVerInfo? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(version)) return false;
        var m = SemVerRegex().Match(version.Trim());
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups["maj"].Value, out int maj) ||
            !int.TryParse(m.Groups["min"].Value, out int min) ||
            !int.TryParse(m.Groups["pat"].Value, out int pat))
            return false;

        string? pre = m.Groups["pre"].Success ? m.Groups["pre"].Value : null;
        parsed = new SemVerInfo(maj, min, pat, pre);
        return true;
    }

    public static int CompareVersions(string left, string right)
    {
        if (!TryParseSemVer(left, out var l) || l is null)
            throw new FormatException($"Versão SemVer inválida: '{left}'.");
        if (!TryParseSemVer(right, out var r) || r is null)
            throw new FormatException($"Versão SemVer inválida: '{right}'.");
        return l.CompareTo(r);
    }

    public static bool IsAuthorizedPackageUrl(string? url, bool allowLoopbackTestChannel)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (allowLoopbackTestChannel && uri.IsLoopback && uri.Scheme is "http" or "https")
            return true;

        if (uri.Scheme != Uri.UriSchemeHttps)
            return false;

        return OfficialHosts.Contains(uri.Host);
    }

    public static ManifestValidationResult Validate(
        SelfUpdateManifest manifest,
        string installedVersion,
        UpdateChannel selectedChannel,
        TrustedPublicKeyRing keyRing,
        IReadOnlyCollection<string>? quarantinedVersions = null,
        bool allowLoopbackTestChannel = false,
        bool isAutomaticInstall = false,
        DateTimeOffset? utcNow = null)
    {
        var sigRes = ManifestSignatureService.Verify(manifest, keyRing, utcNow);
        if (sigRes.Status != SignatureStatus.Valid)
            return new ManifestValidationResult(false, false, false, false, sigRes.Message, sigRes);

        if (!string.Equals(manifest.ProductId, ExpectedProductId, StringComparison.Ordinal))
            return Fail($"Produto inválido no manifesto ('{manifest.ProductId}').", sigRes);

        if (manifest.ManifestSchemaVersion != CurrentManifestSchemaVersion)
            return Fail($"Versão de esquema de manifesto incompatível ({manifest.ManifestSchemaVersion}).", sigRes);

        if (!string.Equals(manifest.Platform, "win", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(manifest.Architecture, "x64", StringComparison.OrdinalIgnoreCase))
            return Fail($"Plataforma ou arquitetura incompatível ({manifest.Platform}/{manifest.Architecture}).", sigRes);

        if (!IsAuthorizedPackageUrl(manifest.PackageUrl, allowLoopbackTestChannel))
            return Fail($"Origem de pacote não autorizada: '{manifest.PackageUrl}'.", sigRes);

        if (manifest.PackageSizeBytes <= 0 || manifest.PackageSizeBytes > MaxSelfUpdatePackageBytes)
            return Fail($"Tamanho de pacote fora dos limites ({manifest.PackageSizeBytes} bytes).", sigRes);

        if (!Sha256HexRegex().IsMatch(manifest.Sha256 ?? ""))
            return Fail("SHA-256 inválido no manifesto.", sigRes);

        if (manifest.IpcProtocolVersion != Contracts.IpcProtocol.CurrentVersion)
            return Fail($"Protocolo IPC do pacote ({manifest.IpcProtocolVersion}) difere do suportado ({Contracts.IpcProtocol.CurrentVersion}).", sigRes);

        if (manifest.DataSchemaVersion <= 0 || manifest.DataSchemaVersion > CurrentDataSchemaVersion)
            return Fail($"Esquema de dados ({manifest.DataSchemaVersion}) incompatível.", sigRes);

        if (!TryParseSemVer(manifest.Version, out var targetVer) || targetVer is null)
            return Fail($"Versão alvo inválida: '{manifest.Version}'.", sigRes);

        if (!TryParseSemVer(installedVersion, out var currentVer) || currentVer is null)
            return Fail($"Versão instalada inválida: '{installedVersion}'.", sigRes);

        if (!TryParseSemVer(manifest.MinCompatibleVersion, out var minVer) || minVer is null)
            return Fail($"Versão mínima compatível inválida: '{manifest.MinCompatibleVersion}'.", sigRes);

        if (currentVer.CompareTo(minVer) < 0)
            return Fail($"A versão instalada ({installedVersion}) é inferior à mínima compatível ({manifest.MinCompatibleVersion}).", sigRes);

        if (selectedChannel == UpdateChannel.Stable && (targetVer.IsPrerelease || manifest.Channel == UpdateChannel.Preview))
            return new ManifestValidationResult(false, false, BlockedByChannel: true, false, $"O canal Stable não aceita versões preview ({manifest.Version}).", sigRes);

        bool isNewer = targetVer.CompareTo(currentVer) > 0;
        if (!isNewer)
            return Fail($"Versão {manifest.Version} não é superior à versão atual ({installedVersion}); downgrade bloqueado.", sigRes);

        if (quarantinedVersions is not null && quarantinedVersions.Contains(manifest.Version, StringComparer.OrdinalIgnoreCase))
            return new ManifestValidationResult(false, true, false, BlockedByQuarantine: true, $"A versão {manifest.Version} encontra-se em quarentena.", sigRes);

        if (isAutomaticInstall && manifest.IrreversibleDataMigration)
            return Fail("Atualização exige migração irreversível de dados e está bloqueada para aplicação automática.", sigRes);

        return new ManifestValidationResult(true, true, false, false, $"Manifesto {manifest.Version} válido e autenticado.", sigRes);
    }

    private static ManifestValidationResult Fail(string reason, SignatureVerificationResult sig) =>
        new(false, false, false, false, reason, sig);
}
