namespace CS2Servers.Core.Operations;

public enum BasePathSafetyStatus
{
    ConfirmedV2,
    ReadyEmpty,
    RecognizedV2Residual,
    BlockedV1Path,
    UncertainOwnership,
    InvalidPath
}

public sealed record BasePathSafetyAssessment(
    string? NormalizedPath,
    BasePathSafetyStatus Status,
    bool IsSafeForAutomaticWrite,
    bool CanPrepareWithUserConsent,
    IReadOnlyList<string> UnknownEntries,
    string Message);

public static class BasePathSafetyValidator
{
    public const string V2MarkerFileName = ".cs2servers-v2";

    private static readonly HashSet<string> RecognizedV2RootEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs2servers-v2",
        "plugin-updates.json",
        "plugin-updates.json.bak",
        "plugin-updates.json.tmp",
        "history.json",
        "history.json.tmp",
        "operation.json",
        "operation.json.tmp",
        "maintenance.lock",
        "worker-base.lock",
        "extensions-history.json",
        "extensions-history.json.bak",
        "extensions-verification-state.json",
        "extensions-verification-state.json.tmp",
        "workshop-library.json",
        "workshop-library.json.bak",
        "runtime-runs",
        "steamcmd",
        "cs2-base"
    };

    private static readonly string[] V1SignatureNames =
    [
        "MasterServer.exe",
        "CS2Manager.exe",
        "servers.json"
    ];

    public static bool IsV1Path(string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        string normalized;
        try
        {
            normalized = Path.GetFullPath(candidatePath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (string.Equals(normalized, @"C:\CS2Manager", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(@"C:\CS2Manager\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Directory.Exists(normalized) && !File.Exists(Path.Combine(normalized, V2MarkerFileName)))
        {
            foreach (string sig in V1SignatureNames)
            {
                if (File.Exists(Path.Combine(normalized, sig)))
                    return true;
            }
        }

        return false;
    }

    public static BasePathSafetyAssessment Assess(string? candidateRoot)
    {
        if (string.IsNullOrWhiteSpace(candidateRoot) ||
            !Path.IsPathFullyQualified(candidateRoot.Trim()) ||
            candidateRoot.Trim().StartsWith(@"\\", StringComparison.Ordinal))
        {
            return new BasePathSafetyAssessment(
                null,
                BasePathSafetyStatus.InvalidPath,
                IsSafeForAutomaticWrite: false,
                CanPrepareWithUserConsent: false,
                [],
                "Escolha um diretório local absoluto exclusivo para a base CS2 da V2.");
        }

        string full;
        try
        {
            full = Path.GetFullPath(candidateRoot.Trim()).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new BasePathSafetyAssessment(
                null,
                BasePathSafetyStatus.InvalidPath,
                IsSafeForAutomaticWrite: false,
                CanPrepareWithUserConsent: false,
                [],
                "O caminho indicado para a base CS2 é inválido.");
        }

        string? driveRoot = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(full, driveRoot, StringComparison.OrdinalIgnoreCase))
        {
            return new BasePathSafetyAssessment(
                full,
                BasePathSafetyStatus.InvalidPath,
                IsSafeForAutomaticWrite: false,
                CanPrepareWithUserConsent: false,
                [],
                "Escolha uma subpasta própria para a base CS2 da V2.");
        }

        try
        {
            for (var parent = new DirectoryInfo(full); parent is not null; parent = parent.Parent)
            {
                if (parent.Exists && parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return new BasePathSafetyAssessment(
                        full,
                        BasePathSafetyStatus.InvalidPath,
                        IsSafeForAutomaticWrite: false,
                        CanPrepareWithUserConsent: false,
                        [],
                        "O diretório da base CS2 não pode atravessar ligações de diretório.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BasePathSafetyAssessment(
                full,
                BasePathSafetyStatus.InvalidPath,
                IsSafeForAutomaticWrite: false,
                CanPrepareWithUserConsent: false,
                [],
                "Não foi possível inspecionar o diretório da base CS2.");
        }

        if (IsV1Path(full))
        {
            return new BasePathSafetyAssessment(
                full,
                BasePathSafetyStatus.BlockedV1Path,
                IsSafeForAutomaticWrite: false,
                CanPrepareWithUserConsent: false,
                [],
                $"O caminho '{full}' pertence à instalação V1 (C:\\CS2Manager). Operações de escrita foram bloqueadas para proteger a V1. Selecione ou prepare uma base exclusiva da V2; os dados existentes foram preservados.");
        }

        if (!Directory.Exists(full))
        {
            return new BasePathSafetyAssessment(
                full,
                BasePathSafetyStatus.ReadyEmpty,
                IsSafeForAutomaticWrite: false,
                CanPrepareWithUserConsent: true,
                [],
                "Pasta pronta a ser preparada como base exclusiva da V2.");
        }

        if (File.Exists(Path.Combine(full, V2MarkerFileName)))
        {
            return new BasePathSafetyAssessment(
                full,
                BasePathSafetyStatus.ConfirmedV2,
                IsSafeForAutomaticWrite: true,
                CanPrepareWithUserConsent: true,
                [],
                "Base exclusiva da V2 confirmada (.cs2servers-v2).");
        }

        string[] entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(full)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Cast<string>()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BasePathSafetyAssessment(
                full,
                BasePathSafetyStatus.UncertainOwnership,
                IsSafeForAutomaticWrite: false,
                CanPrepareWithUserConsent: false,
                [],
                $"Não foi possível listar o conteúdo de '{full}'. Selecione ou prepare uma base exclusiva da V2.");
        }

        if (entries.Length == 0)
        {
            return new BasePathSafetyAssessment(
                full,
                BasePathSafetyStatus.ReadyEmpty,
                IsSafeForAutomaticWrite: false,
                CanPrepareWithUserConsent: true,
                [],
                "Pasta vazia pronta a ser preparada como base exclusiva da V2.");
        }

        string[] unknown = entries
            .Where(name => !RecognizedV2RootEntries.Contains(name))
            .ToArray();

        if (unknown.Length == 0)
        {
            return new BasePathSafetyAssessment(
                full,
                BasePathSafetyStatus.RecognizedV2Residual,
                IsSafeForAutomaticWrite: false,
                CanPrepareWithUserConsent: true,
                [],
                "A pasta contém apenas ficheiros residuais reconhecidos da V2 sem marca raiz (.cs2servers-v2). Pode ser preparada novamente sem apagar os ficheiros existentes.");
        }

        string[] sample = unknown.Take(10).ToArray();
        string suffix = unknown.Length > sample.Length ? $" (+{unknown.Length - sample.Length} mais)" : "";
        return new BasePathSafetyAssessment(
            full,
            BasePathSafetyStatus.UncertainOwnership,
            IsSafeForAutomaticWrite: false,
            CanPrepareWithUserConsent: false,
            sample,
            $"Propriedade incerta em '{full}': encontrados ficheiros/pastas desconhecidos ({string.Join(", ", sample)}{suffix}). Selecione uma pasta vazia ou uma base exclusiva da V2. Nenhum ficheiro foi apagado.");
    }

    public static (bool IsAllowed, BasePathSafetyAssessment Assessment) ValidateForAutomaticWrite(string? candidateRoot)
    {
        var assessment = Assess(candidateRoot);
        return (assessment.IsSafeForAutomaticWrite, assessment);
    }
}
