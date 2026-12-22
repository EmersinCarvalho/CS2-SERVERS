using System.Globalization;
using System.Text.RegularExpressions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Desktop.ViewModels;

public enum Cs2BaseStepStatus
{
    Waiting,
    Pending,
    Active,
    Completed,
    Cancelled,
    Failed,
    Blocked
}

public sealed record Cs2BaseStepInfo(
    int Index,
    string Title,
    Cs2BaseStepStatus Status,
    string StatusLabel);

public enum Cs2BaseOperationPhase
{
    None,
    PreparingSteamCmd,
    DownloadingBase,
    Preallocating,
    Reconfiguring,
    Committing,
    ValidatingFiles,
    UnknownSteamPhase,
    Cancelling
}

public sealed record SteamCmdProgressSnapshot(
    Cs2BaseOperationPhase Phase,
    string PhaseLabel,
    double? Percent,
    bool IsDownloadOnly,
    string ProgressCaption,
    string? CollapseKey)
{
    private static readonly Regex ProgressLineRegex = new(
        @"^SteamCMD\s+(?<phase>a transferir|a validar|a preparar espaço|a configurar|a concluir|em curso):\s*(?<pct>[0-9]+(?:[.,][0-9]+)?)%$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static SteamCmdProgressSnapshot ParseProgressMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return new(Cs2BaseOperationPhase.None, "A aguardar", null, false, "A aguardar progresso do SteamCMD…", null);

        string trimmed = message.Trim();

        if (trimmed.StartsWith("A cancelar", StringComparison.OrdinalIgnoreCase))
            return new(Cs2BaseOperationPhase.Cancelling, "A cancelar", null, false, "A cancelar operação SteamCMD…", null);

        if (trimmed.StartsWith("A transferir e preparar SteamCMD", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("A transferir SteamCMD", StringComparison.OrdinalIgnoreCase))
            return new(Cs2BaseOperationPhase.PreparingSteamCmd, "Preparar SteamCMD", null, false, "A transferir e preparar SteamCMD…", null);

        if (trimmed.StartsWith("SteamCMD a verificar e instalar a base CS2", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("A verificar auto-atualização", StringComparison.OrdinalIgnoreCase))
            return new(Cs2BaseOperationPhase.DownloadingBase, "A comunicar com SteamCMD", null, false, "A aguardar progresso do SteamCMD…", null);

        var match = ProgressLineRegex.Match(trimmed);
        if (match.Success)
        {
            string phaseRaw = match.Groups["phase"].Value.ToLowerInvariant();
            string pctRaw = match.Groups["pct"].Value.Replace(',', '.');
            double? pct = double.TryParse(pctRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                ? Math.Clamp(parsed, 0, 100)
                : null;
            string pctDisplay = pct is double p ? p.ToString("0.#", CultureInfo.GetCultureInfo("pt-PT")) : match.Groups["pct"].Value;

            return phaseRaw switch
            {
                "a transferir" => new(
                    Cs2BaseOperationPhase.DownloadingBase,
                    "Transferência",
                    pct,
                    IsDownloadOnly: true,
                    $"Transferência: {pctDisplay}% (progresso da fase reportado pelo SteamCMD)",
                    CollapseKey: "steamcmd:downloading"),
                "a validar" => new(
                    Cs2BaseOperationPhase.ValidatingFiles,
                    "Verificação de ficheiros",
                    pct,
                    IsDownloadOnly: false,
                    $"Verificação de ficheiros: {pctDisplay}%",
                    CollapseKey: "steamcmd:validating"),
                "a preparar espaço" => new(
                    Cs2BaseOperationPhase.Preallocating,
                    "A preparar espaço",
                    pct,
                    IsDownloadOnly: false,
                    $"A preparar espaço: {pctDisplay}%",
                    CollapseKey: "steamcmd:preallocating"),
                "a configurar" => new(
                    Cs2BaseOperationPhase.Reconfiguring,
                    "A configurar",
                    pct,
                    IsDownloadOnly: false,
                    $"A configurar: {pctDisplay}%",
                    CollapseKey: "steamcmd:reconfiguring"),
                "a concluir" => new(
                    Cs2BaseOperationPhase.Committing,
                    "A concluir",
                    pct,
                    IsDownloadOnly: false,
                    $"A concluir: {pctDisplay}%",
                    CollapseKey: "steamcmd:committing"),
                _ => new(
                    Cs2BaseOperationPhase.UnknownSteamPhase,
                    "Progresso SteamCMD",
                    pct,
                    IsDownloadOnly: false,
                    $"Progresso SteamCMD: {pctDisplay}%",
                    CollapseKey: "steamcmd:unknown")
            };
        }

        return new(Cs2BaseOperationPhase.None, "Operação em curso", null, false, trimmed, null);
    }
}

public sealed record SteamCmdConsoleEntry(
    string DisplayText,
    string? CollapseKey,
    DateTimeOffset FirstTimestamp,
    DateTimeOffset LastTimestamp,
    int CollapsedCount,
    string LatestRawMessage);

public sealed class SteamCmdConsoleBuffer(int maxEntries = 300)
{
    private readonly List<SteamCmdConsoleEntry> entries = [];
    public int MaxEntries { get; } = Math.Max(10, maxEntries);
    public int TotalCollapsedUpdates { get; private set; }
    public IReadOnlyList<SteamCmdConsoleEntry> Entries => entries;

    public void Append(string message, DateTimeOffset? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        var now = timestamp ?? DateTimeOffset.Now;
        string raw = message.TrimEnd();
        var parsed = SteamCmdProgressSnapshot.ParseProgressMessage(raw);

        if (parsed.CollapseKey is not null && entries.Count > 0 && entries[^1].CollapseKey == parsed.CollapseKey)
        {
            var prev = entries[^1];
            int count = prev.CollapsedCount + 1;
            TotalCollapsedUpdates++;
            string range = $"{prev.FirstTimestamp.LocalDateTime:HH:mm:ss} → {now.LocalDateTime:HH:mm:ss}";
            string label = parsed.IsDownloadOnly
                ? $"Transferência: {FormatPercent(parsed.Percent)}%"
                : parsed.PhaseLabel + (parsed.Percent is not null ? $": {FormatPercent(parsed.Percent)}%" : "");
            entries[^1] = prev with
            {
                DisplayText = $"[{range}] {label} ({count} atualizações agrupadas)",
                LastTimestamp = now,
                CollapsedCount = count,
                LatestRawMessage = raw
            };
            return;
        }

        string display = parsed.CollapseKey is not null
            ? $"[{now.LocalDateTime:HH:mm:ss}] {(parsed.IsDownloadOnly ? $"Transferência: {FormatPercent(parsed.Percent)}%" : parsed.PhaseLabel + (parsed.Percent is not null ? $": {FormatPercent(parsed.Percent)}%" : ""))}"
            : $"[{now.LocalDateTime:HH:mm:ss}] {raw}";

        entries.Add(new SteamCmdConsoleEntry(display, parsed.CollapseKey, now, now, 1, raw));
        while (entries.Count > MaxEntries)
            entries.RemoveAt(0);
    }

    public IReadOnlyList<string> Filter(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return entries.Select(e => e.DisplayText).ToArray();

        string needle = query.Trim();
        return entries
            .Where(e => e.DisplayText.Contains(needle, StringComparison.OrdinalIgnoreCase)
                        || e.LatestRawMessage.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.DisplayText)
            .ToArray();
    }

    public string FormatSummary(bool isExpanded)
    {
        string prefix = isExpanded ? "Expandida" : "Recolhida";
        string linesText = entries.Count == 1 ? "1 linha" : $"{entries.Count} linhas";
        if (TotalCollapsedUpdates > 0)
            return $"{prefix} · {linesText} · {TotalCollapsedUpdates} atualizações agrupadas";
        return $"{prefix} · {linesText}";
    }

    public void Clear()
    {
        entries.Clear();
        TotalCollapsedUpdates = 0;
    }

    private static string FormatPercent(double? percent) =>
        percent is double p ? p.ToString("0.#", CultureInfo.GetCultureInfo("pt-PT")) : "—";
}

public sealed record Cs2BaseDerivedState(
    string PrimaryStatusTitle,
    string PrimaryStatusSubtitle,
    string OperationalMessage,
    string StatusTone,
    string PrimaryActionLabel,
    bool PrimaryActionEnabled,
    bool ShowPrimaryAction,
    bool ShowInspectAction,
    bool ShowInspectFailureAction,
    bool ShowCancelAction,
    bool ShowActiveOperationPanel,
    string ActivePhaseBadge,
    string ActiveProgressCaption,
    double? ActivePercent,
    bool IsIndeterminate,
    bool LockPathControls,
    string RootBadgeLabel,
    string RootBadgeTone,
    string SteamCmdBadgeLabel,
    string SteamCmdBadgeTone,
    string ExeBadgeLabel,
    string ExeBadgeTone,
    string ManifestBadgeLabel,
    string ManifestBadgeTone,
    string BuildValue,
    string BuildSubtitle,
    IReadOnlyList<Cs2BaseStepInfo> Steps);

public static class Cs2BasePresentationModel
{
    public static Cs2BaseDerivedState Evaluate(
        BasePathSafetyAssessment? safety,
        InstallationInspection? info,
        bool isInspecting,
        bool isOperating,
        SteamCmdProgressSnapshot? activeProgress,
        bool isCancelling,
        string? invalidPathError,
        Cs2BaseOperationPhase lastObservedPhase = Cs2BaseOperationPhase.None)
    {
        if (safety is null && invalidPathError is not null)
        {
            return new Cs2BaseDerivedState(
                PrimaryStatusTitle: "Caminho inválido",
                PrimaryStatusSubtitle: "Operações bloqueadas até escolher um diretório válido",
                OperationalMessage: invalidPathError,
                StatusTone: "Error",
                PrimaryActionLabel: "Instalar base CS2",
                PrimaryActionEnabled: false,
                ShowPrimaryAction: true,
                ShowInspectAction: true,
                ShowInspectFailureAction: false,
                ShowCancelAction: false,
                ShowActiveOperationPanel: false,
                ActivePhaseBadge: "",
                ActiveProgressCaption: "",
                ActivePercent: null,
                IsIndeterminate: false,
                LockPathControls: false,
                RootBadgeLabel: "Inválido",
                RootBadgeTone: "Error",
                SteamCmdBadgeLabel: "Indisponível",
                SteamCmdBadgeTone: "Error",
                ExeBadgeLabel: "Indisponível",
                ExeBadgeTone: "Error",
                ManifestBadgeLabel: "Indisponível",
                ManifestBadgeTone: "Error",
                BuildValue: "Desconhecido",
                BuildSubtitle: "Caminho inválido",
                Steps: BuildAllBlockedSteps("Bloqueado"));
        }

        if (isOperating)
        {
            var snap = activeProgress ?? new SteamCmdProgressSnapshot(
                Cs2BaseOperationPhase.PreparingSteamCmd,
                "A preparar",
                null,
                false,
                "A iniciar operação…",
                null);
            var effectivePhase = isCancelling ? Cs2BaseOperationPhase.Cancelling : snap.Phase;
            string phaseBadge = isCancelling ? "A cancelar" : snap.PhaseLabel;
            string title = isCancelling
                ? "A cancelar operação"
                : effectivePhase switch
                {
                    Cs2BaseOperationPhase.PreparingSteamCmd => "A preparar SteamCMD",
                    Cs2BaseOperationPhase.ValidatingFiles => "A verificar ficheiros",
                    Cs2BaseOperationPhase.Preallocating => "A preparar espaço",
                    Cs2BaseOperationPhase.Reconfiguring => "A configurar base",
                    Cs2BaseOperationPhase.Committing => "A concluir instalação",
                    Cs2BaseOperationPhase.DownloadingBase when snap.IsDownloadOnly => "A transferir base CS2",
                    Cs2BaseOperationPhase.DownloadingBase => "SteamCMD em execução",
                    _ => "Operação em curso"
                };

            return new Cs2BaseDerivedState(
                PrimaryStatusTitle: title,
                PrimaryStatusSubtitle: isCancelling
                    ? "A interromper processo SteamCMD em segurança"
                    : (snap.IsDownloadOnly
                        ? "O progresso apresentado refere-se apenas à fase de transferência"
                        : "Acompanhe a fase atual reportada pelo SteamCMD"),
                OperationalMessage: isCancelling ? "A cancelar operação SteamCMD…" : snap.ProgressCaption,
                StatusTone: isCancelling ? "Warning" : "Info",
                PrimaryActionLabel: "Em execução…",
                PrimaryActionEnabled: false,
                ShowPrimaryAction: false,
                ShowInspectAction: false,
                ShowInspectFailureAction: false,
                ShowCancelAction: true,
                ShowActiveOperationPanel: true,
                ActivePhaseBadge: phaseBadge,
                ActiveProgressCaption: isCancelling ? "A cancelar operação SteamCMD…" : snap.ProgressCaption,
                ActivePercent: isCancelling ? null : snap.Percent,
                IsIndeterminate: isCancelling || snap.Percent is null,
                LockPathControls: true,
                RootBadgeLabel: info?.IsPreparedV2Root == true ? "Confirmada V2" : "A preparar",
                RootBadgeTone: info?.IsPreparedV2Root == true ? "Success" : "Info",
                SteamCmdBadgeLabel: info?.SteamCmdPresent == true ? "Instalado" : (effectivePhase == Cs2BaseOperationPhase.PreparingSteamCmd ? "A transferir" : "A aguardar"),
                SteamCmdBadgeTone: info?.SteamCmdPresent == true ? "Success" : "Info",
                ExeBadgeLabel: "A aguardar",
                ExeBadgeTone: "Neutral",
                ManifestBadgeLabel: "A aguardar",
                ManifestBadgeTone: "Neutral",
                BuildValue: string.IsNullOrWhiteSpace(info?.BuildId) ? "Desconhecido" : info.BuildId,
                BuildSubtitle: "A aguardar verificação final",
                Steps: BuildActiveSteps(effectivePhase, info?.SteamCmdPresent == true, isCancelling));
        }

        if (safety is not null && safety.Status is BasePathSafetyStatus.BlockedV1Path or BasePathSafetyStatus.UncertainOwnership or BasePathSafetyStatus.InvalidPath)
        {
            bool isV1 = safety.Status == BasePathSafetyStatus.BlockedV1Path;
            string title = safety.Status == BasePathSafetyStatus.InvalidPath ? "Caminho inválido" : "Caminho protegido";
            string subtitle = isV1
                ? "Operações de escrita e instalação bloqueadas (pasta da V1)"
                : (safety.Status == BasePathSafetyStatus.UncertainOwnership
                    ? "Propriedade incerta · operações bloqueadas até escolher base V2"
                    : "Operações bloqueadas");

            return new Cs2BaseDerivedState(
                PrimaryStatusTitle: title,
                PrimaryStatusSubtitle: subtitle,
                OperationalMessage: isV1
                    ? "Caminho protegido da V1: as operações nesta base estão bloqueadas. Escolha uma pasta exclusiva da V2."
                    : safety.Message,
                StatusTone: "Error",
                PrimaryActionLabel: "Instalar base CS2",
                PrimaryActionEnabled: false,
                ShowPrimaryAction: true,
                ShowInspectAction: true,
                ShowInspectFailureAction: false,
                ShowCancelAction: false,
                ShowActiveOperationPanel: false,
                ActivePhaseBadge: "",
                ActiveProgressCaption: "",
                ActivePercent: null,
                IsIndeterminate: false,
                LockPathControls: false,
                RootBadgeLabel: isV1 ? "V1 bloqueada" : (safety.Status == BasePathSafetyStatus.UncertainOwnership ? "Propriedade incerta" : "Inválido"),
                RootBadgeTone: "Error",
                SteamCmdBadgeLabel: info?.SteamCmdPresent == true ? "Instalado" : "A aguardar",
                SteamCmdBadgeTone: info?.SteamCmdPresent == true ? "Success" : "Neutral",
                ExeBadgeLabel: info?.Cs2ExecutablePresent == true ? "Presente" : "A aguardar",
                ExeBadgeTone: info?.Cs2ExecutablePresent == true ? "Success" : "Neutral",
                ManifestBadgeLabel: FormatUnverifiedManifestBadge(info, endedWithIssue: false),
                ManifestBadgeTone: info?.ManifestValid == true ? "Success" : (info?.BuildId is not null ? "Warning" : "Neutral"),
                BuildValue: string.IsNullOrWhiteSpace(info?.BuildId) ? "Desconhecido" : info.BuildId,
                BuildSubtitle: info?.ManifestValid == true ? "Manifesto 730 válido (informativo · base bloqueada)" : "Informação secundária · base bloqueada",
                Steps: BuildAllBlockedSteps("Bloqueado"));
        }

        if (isInspecting || info is null)
        {
            return new Cs2BaseDerivedState(
                PrimaryStatusTitle: "A verificar caminho…",
                PrimaryStatusSubtitle: "A inspecionar diretório, executável e manifesto",
                OperationalMessage: "A verificar o estado real da base CS2…",
                StatusTone: "Info",
                PrimaryActionLabel: "Instalar base CS2",
                PrimaryActionEnabled: false,
                ShowPrimaryAction: true,
                ShowInspectAction: false,
                ShowInspectFailureAction: false,
                ShowCancelAction: false,
                ShowActiveOperationPanel: false,
                ActivePhaseBadge: "",
                ActiveProgressCaption: "",
                ActivePercent: null,
                IsIndeterminate: false,
                LockPathControls: true,
                RootBadgeLabel: "A verificar",
                RootBadgeTone: "Info",
                SteamCmdBadgeLabel: "A aguardar",
                SteamCmdBadgeTone: "Neutral",
                ExeBadgeLabel: "A aguardar",
                ExeBadgeTone: "Neutral",
                ManifestBadgeLabel: "A aguardar",
                ManifestBadgeTone: "Neutral",
                BuildValue: "Desconhecido",
                BuildSubtitle: "A aguardar leitura do manifesto",
                Steps:
                [
                    new(1, "Preparar SteamCMD", Cs2BaseStepStatus.Waiting, "A aguardar"),
                    new(2, "Transferir base", Cs2BaseStepStatus.Waiting, "A aguardar"),
                    new(3, "Verificar ficheiros", Cs2BaseStepStatus.Active, "A verificar"),
                    new(4, "Pronto", Cs2BaseStepStatus.Waiting, "A aguardar")
                ]);
        }

        bool isCancelled = info.OperationStatus.StartsWith("Cancelada", StringComparison.OrdinalIgnoreCase);
        bool isInterrupted = info.OperationStatus.StartsWith("Operação anterior interrompida", StringComparison.OrdinalIgnoreCase);
        bool isFailed = info.OperationStatus.StartsWith("Falha", StringComparison.OrdinalIgnoreCase);
        bool hasResidualWarning = safety?.Status == BasePathSafetyStatus.RecognizedV2Residual;

        string rootLabel = info.IsPreparedV2Root
            ? "Confirmada V2"
            : (hasResidualWarning ? "Resíduos V2" : "Pronta a preparar");
        string rootTone = info.IsPreparedV2Root ? "Success" : (hasResidualWarning ? "Warning" : "Neutral");

        if (info.IsBaseVerified)
        {
            return new Cs2BaseDerivedState(
                PrimaryStatusTitle: "Base verificada",
                PrimaryStatusSubtitle: "Caminho V2, executável cs2.exe e manifesto AppID 730 confirmados",
                OperationalMessage: info.OperationStatus,
                StatusTone: "Success",
                PrimaryActionLabel: "Atualizar / verificar base",
                PrimaryActionEnabled: true,
                ShowPrimaryAction: true,
                ShowInspectAction: true,
                ShowInspectFailureAction: false,
                ShowCancelAction: false,
                ShowActiveOperationPanel: false,
                ActivePhaseBadge: "",
                ActiveProgressCaption: "",
                ActivePercent: null,
                IsIndeterminate: false,
                LockPathControls: false,
                RootBadgeLabel: "Confirmada V2",
                RootBadgeTone: "Success",
                SteamCmdBadgeLabel: "Instalado",
                SteamCmdBadgeTone: "Success",
                ExeBadgeLabel: "Confirmado",
                ExeBadgeTone: "Success",
                ManifestBadgeLabel: info.BuildId is not null ? $"Confirmado ({info.BuildId})" : "Confirmado",
                ManifestBadgeTone: "Success",
                BuildValue: string.IsNullOrWhiteSpace(info.BuildId) ? "Desconhecido" : info.BuildId,
                BuildSubtitle: "Manifesto 730 confirmado",
                Steps:
                [
                    new(1, "Preparar SteamCMD", Cs2BaseStepStatus.Completed, "Concluído"),
                    new(2, "Transferir base", Cs2BaseStepStatus.Completed, "Concluído"),
                    new(3, "Verificar ficheiros", Cs2BaseStepStatus.Completed, "Concluído"),
                    new(4, "Pronto", Cs2BaseStepStatus.Completed, "Pronto")
                ]);
        }

        if (isCancelled)
        {
            return new Cs2BaseDerivedState(
                PrimaryStatusTitle: "Operação cancelada",
                PrimaryStatusSubtitle: "A base parcial ou anterior exige nova verificação antes de iniciar servidores",
                OperationalMessage: info.OperationStatus,
                StatusTone: "Warning",
                PrimaryActionLabel: "Retomar instalação",
                PrimaryActionEnabled: true,
                ShowPrimaryAction: true,
                ShowInspectAction: true,
                ShowInspectFailureAction: false,
                ShowCancelAction: false,
                ShowActiveOperationPanel: false,
                ActivePhaseBadge: "",
                ActiveProgressCaption: "",
                ActivePercent: null,
                IsIndeterminate: false,
                LockPathControls: false,
                RootBadgeLabel: rootLabel,
                RootBadgeTone: rootTone,
                SteamCmdBadgeLabel: info.SteamCmdPresent ? "Instalado" : "Ausente",
                SteamCmdBadgeTone: info.SteamCmdPresent ? "Success" : "Warning",
                ExeBadgeLabel: info.Cs2ExecutablePresent ? "Presente" : "Ausente",
                ExeBadgeTone: info.Cs2ExecutablePresent ? "Warning" : "Warning",
                ManifestBadgeLabel: FormatUnverifiedManifestBadge(info, endedWithIssue: true),
                ManifestBadgeTone: info.ManifestValid ? "Warning" : "Warning",
                BuildValue: string.IsNullOrWhiteSpace(info.BuildId) ? "Desconhecido" : info.BuildId,
                BuildSubtitle: info.ManifestValid ? "Manifesto 730 válido · verificação cancelada" : "Manifesto ausente ou incompleto",
                Steps: BuildHaltedSteps(Cs2BaseStepStatus.Cancelled, "Cancelado", info, lastObservedPhase));
        }

        if (isInterrupted)
        {
            return new Cs2BaseDerivedState(
                PrimaryStatusTitle: "Operação interrompida",
                PrimaryStatusSubtitle: "O gestor fechou durante uma operação anterior · retome ou verifique a base",
                OperationalMessage: info.OperationStatus,
                StatusTone: "Warning",
                PrimaryActionLabel: "Retomar verificação",
                PrimaryActionEnabled: true,
                ShowPrimaryAction: true,
                ShowInspectAction: true,
                ShowInspectFailureAction: false,
                ShowCancelAction: false,
                ShowActiveOperationPanel: false,
                ActivePhaseBadge: "",
                ActiveProgressCaption: "",
                ActivePercent: null,
                IsIndeterminate: false,
                LockPathControls: false,
                RootBadgeLabel: rootLabel,
                RootBadgeTone: rootTone,
                SteamCmdBadgeLabel: info.SteamCmdPresent ? "Instalado" : "Ausente",
                SteamCmdBadgeTone: info.SteamCmdPresent ? "Success" : "Warning",
                ExeBadgeLabel: info.Cs2ExecutablePresent ? "Presente" : "Ausente",
                ExeBadgeTone: "Warning",
                ManifestBadgeLabel: FormatUnverifiedManifestBadge(info, endedWithIssue: true),
                ManifestBadgeTone: "Warning",
                BuildValue: string.IsNullOrWhiteSpace(info.BuildId) ? "Desconhecido" : info.BuildId,
                BuildSubtitle: info.ManifestValid ? "Manifesto 730 válido · revalidação necessária" : "Manifesto ausente ou incompleto",
                Steps: BuildHaltedSteps(Cs2BaseStepStatus.Cancelled, "Interrompido", info, lastObservedPhase));
        }

        if (isFailed)
        {
            return new Cs2BaseDerivedState(
                PrimaryStatusTitle: "Falha na operação",
                PrimaryStatusSubtitle: "Consulte os detalhes na consola ou histórico e tente novamente",
                OperationalMessage: info.OperationStatus,
                StatusTone: "Error",
                PrimaryActionLabel: "Tentar novamente",
                PrimaryActionEnabled: true,
                ShowPrimaryAction: true,
                ShowInspectAction: true,
                ShowInspectFailureAction: true,
                ShowCancelAction: false,
                ShowActiveOperationPanel: false,
                ActivePhaseBadge: "",
                ActiveProgressCaption: "",
                ActivePercent: null,
                IsIndeterminate: false,
                LockPathControls: false,
                RootBadgeLabel: rootLabel,
                RootBadgeTone: rootTone,
                SteamCmdBadgeLabel: info.SteamCmdPresent ? "Instalado" : "Ausente",
                SteamCmdBadgeTone: info.SteamCmdPresent ? "Success" : "Error",
                ExeBadgeLabel: info.Cs2ExecutablePresent ? "Presente" : "Ausente",
                ExeBadgeTone: info.Cs2ExecutablePresent ? "Warning" : "Error",
                ManifestBadgeLabel: FormatUnverifiedManifestBadge(info, endedWithIssue: true),
                ManifestBadgeTone: info.ManifestValid ? "Warning" : "Error",
                BuildValue: string.IsNullOrWhiteSpace(info.BuildId) ? "Desconhecido" : info.BuildId,
                BuildSubtitle: info.ManifestValid ? "Manifesto 730 válido · operação falhou" : "Manifesto ausente ou incompleto",
                Steps: BuildHaltedSteps(Cs2BaseStepStatus.Failed, "Falhou", info, lastObservedPhase));
        }

        if (info.SteamCmdPresent || info.Cs2ExecutablePresent || info.ManifestValid)
        {
            return new Cs2BaseDerivedState(
                PrimaryStatusTitle: "Verificação pendente",
                PrimaryStatusSubtitle: info.SteamCmdPresent
                    ? "SteamCMD pronto · execute a verificação para confirmar a base CS2"
                    : "Foram detetados ficheiros · conclua a preparação e verificação pela V2",
                OperationalMessage: info.OperationStatus,
                StatusTone: "Warning",
                PrimaryActionLabel: info.Cs2ExecutablePresent ? "Verificar base CS2" : "Continuar instalação",
                PrimaryActionEnabled: true,
                ShowPrimaryAction: true,
                ShowInspectAction: true,
                ShowInspectFailureAction: false,
                ShowCancelAction: false,
                ShowActiveOperationPanel: false,
                ActivePhaseBadge: "",
                ActiveProgressCaption: "",
                ActivePercent: null,
                IsIndeterminate: false,
                LockPathControls: false,
                RootBadgeLabel: rootLabel,
                RootBadgeTone: rootTone,
                SteamCmdBadgeLabel: info.SteamCmdPresent ? "Instalado" : "Ausente",
                SteamCmdBadgeTone: info.SteamCmdPresent ? "Success" : "Warning",
                ExeBadgeLabel: info.Cs2ExecutablePresent ? "Presente" : "A aguardar",
                ExeBadgeTone: info.Cs2ExecutablePresent ? "Warning" : "Neutral",
                ManifestBadgeLabel: FormatUnverifiedManifestBadge(info, endedWithIssue: false),
                ManifestBadgeTone: info.ManifestValid ? "Warning" : "Neutral",
                BuildValue: string.IsNullOrWhiteSpace(info.BuildId) ? "Desconhecido" : info.BuildId,
                BuildSubtitle: info.ManifestValid ? "Manifesto 730 válido · por confirmar" : "Manifesto ausente ou incompleto",
                Steps:
                [
                    new(1, "Preparar SteamCMD", info.SteamCmdPresent ? Cs2BaseStepStatus.Completed : Cs2BaseStepStatus.Pending, info.SteamCmdPresent ? "Concluído" : "Pendente"),
                    new(2, "Transferir base", info.Cs2ExecutablePresent && info.ManifestValid ? Cs2BaseStepStatus.Completed : Cs2BaseStepStatus.Pending, info.Cs2ExecutablePresent && info.ManifestValid ? "Concluído" : "Pendente"),
                    new(3, "Verificar ficheiros", Cs2BaseStepStatus.Pending, "Pendente"),
                    new(4, "Pronto", Cs2BaseStepStatus.Waiting, "A aguardar")
                ]);
        }

        return new Cs2BaseDerivedState(
            PrimaryStatusTitle: "Não instalada",
            PrimaryStatusSubtitle: "Nenhuma base CS2 V2 preparada neste caminho · inicie para instalar SteamCMD e AppID 730",
            OperationalMessage: info.OperationStatus,
            StatusTone: "Neutral",
            PrimaryActionLabel: "Instalar base CS2",
            PrimaryActionEnabled: true,
            ShowPrimaryAction: true,
            ShowInspectAction: true,
            ShowInspectFailureAction: false,
            ShowCancelAction: false,
            ShowActiveOperationPanel: false,
            ActivePhaseBadge: "",
            ActiveProgressCaption: "",
            ActivePercent: null,
            IsIndeterminate: false,
            LockPathControls: false,
            RootBadgeLabel: rootLabel,
            RootBadgeTone: rootTone,
            SteamCmdBadgeLabel: "Ausente",
            SteamCmdBadgeTone: "Neutral",
            ExeBadgeLabel: "A aguardar",
            ExeBadgeTone: "Neutral",
            ManifestBadgeLabel: "A aguardar",
            ManifestBadgeTone: "Neutral",
            BuildValue: "Desconhecido",
            BuildSubtitle: "Aguarda instalação do AppID 730",
            Steps:
            [
                new(1, "Preparar SteamCMD", Cs2BaseStepStatus.Pending, "Pendente"),
                new(2, "Transferir base", Cs2BaseStepStatus.Waiting, "A aguardar"),
                new(3, "Verificar ficheiros", Cs2BaseStepStatus.Waiting, "A aguardar"),
                new(4, "Pronto", Cs2BaseStepStatus.Waiting, "A aguardar")
            ]);
    }

    private static string FormatUnverifiedManifestBadge(InstallationInspection? info, bool endedWithIssue)
    {
        if (info is null) return "A aguardar";
        if (info.ManifestValid) return info.BuildId is not null ? $"Válido ({info.BuildId})" : "Válido";
        if (info.BuildId is not null) return $"Incompleto ({info.BuildId})";
        return endedWithIssue ? "Ausente" : "A aguardar";
    }

    private static IReadOnlyList<Cs2BaseStepInfo> BuildAllBlockedSteps(string label) =>
    [
        new(1, "Preparar SteamCMD", Cs2BaseStepStatus.Blocked, label),
        new(2, "Transferir base", Cs2BaseStepStatus.Blocked, label),
        new(3, "Verificar ficheiros", Cs2BaseStepStatus.Blocked, label),
        new(4, "Pronto", Cs2BaseStepStatus.Blocked, label)
    ];

    private static IReadOnlyList<Cs2BaseStepInfo> BuildActiveSteps(Cs2BaseOperationPhase phase, bool steamPresent, bool isCancelling)
    {
        if (isCancelling)
        {
            return
            [
                new(1, "Preparar SteamCMD", steamPresent ? Cs2BaseStepStatus.Completed : Cs2BaseStepStatus.Cancelled, steamPresent ? "Concluído" : "A cancelar"),
                new(2, "Transferir base", Cs2BaseStepStatus.Cancelled, "A cancelar"),
                new(3, "Verificar ficheiros", Cs2BaseStepStatus.Waiting, "A aguardar"),
                new(4, "Pronto", Cs2BaseStepStatus.Waiting, "A aguardar")
            ];
        }

        return phase switch
        {
            Cs2BaseOperationPhase.PreparingSteamCmd =>
            [
                new(1, "Preparar SteamCMD", Cs2BaseStepStatus.Active, "Em curso"),
                new(2, "Transferir base", Cs2BaseStepStatus.Waiting, "A aguardar"),
                new(3, "Verificar ficheiros", Cs2BaseStepStatus.Waiting, "A aguardar"),
                new(4, "Pronto", Cs2BaseStepStatus.Waiting, "A aguardar")
            ],
            Cs2BaseOperationPhase.ValidatingFiles or Cs2BaseOperationPhase.Committing =>
            [
                new(1, "Preparar SteamCMD", Cs2BaseStepStatus.Completed, "Concluído"),
                new(2, "Transferir base", Cs2BaseStepStatus.Completed, "Concluído"),
                new(3, "Verificar ficheiros", Cs2BaseStepStatus.Active, "Em curso"),
                new(4, "Pronto", Cs2BaseStepStatus.Waiting, "A aguardar")
            ],
            _ =>
            [
                new(1, "Preparar SteamCMD", Cs2BaseStepStatus.Completed, "Concluído"),
                new(2, "Transferir base", Cs2BaseStepStatus.Active, "Em curso"),
                new(3, "Verificar ficheiros", Cs2BaseStepStatus.Waiting, "A aguardar"),
                new(4, "Pronto", Cs2BaseStepStatus.Waiting, "A aguardar")
            ]
        };
    }

    private static IReadOnlyList<Cs2BaseStepInfo> BuildHaltedSteps(
        Cs2BaseStepStatus haltStatus,
        string haltLabel,
        InstallationInspection info,
        Cs2BaseOperationPhase lastObservedPhase)
    {
        if (!info.SteamCmdPresent)
        {
            return
            [
                new(1, "Preparar SteamCMD", haltStatus, haltLabel),
                new(2, "Transferir base", Cs2BaseStepStatus.Waiting, "A aguardar"),
                new(3, "Verificar ficheiros", Cs2BaseStepStatus.Waiting, "A aguardar"),
                new(4, "Pronto", Cs2BaseStepStatus.Waiting, "A aguardar")
            ];
        }

        bool reachedValidation = lastObservedPhase is Cs2BaseOperationPhase.ValidatingFiles or Cs2BaseOperationPhase.Committing
            || (info.Cs2ExecutablePresent && info.ManifestValid);

        if (reachedValidation)
        {
            return
            [
                new(1, "Preparar SteamCMD", Cs2BaseStepStatus.Completed, "Concluído"),
                new(2, "Transferir base", Cs2BaseStepStatus.Completed, "Concluído"),
                new(3, "Verificar ficheiros", haltStatus, haltLabel),
                new(4, "Pronto", Cs2BaseStepStatus.Waiting, "A aguardar")
            ];
        }

        return
        [
            new(1, "Preparar SteamCMD", Cs2BaseStepStatus.Completed, "Concluído"),
            new(2, "Transferir base", haltStatus, haltLabel),
            new(3, "Verificar ficheiros", Cs2BaseStepStatus.Waiting, "A aguardar"),
            new(4, "Pronto", Cs2BaseStepStatus.Waiting, "A aguardar")
        ];
    }
}
