using System.Diagnostics;
using System.Globalization;
using System.Text;
using CS2Servers.Contracts;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Diagnostics;

public static class CentralDiagnosticsService
{
    public static CentralDiagnosticsReportDto BuildReport(
        string profileDirectory,
        string? installRoot,
        WorkerStatusDto workerStatus,
        SelfUpdateStatusDto? selfUpdateStatus,
        ComponentUpdateStoreDocument? componentDoc,
        MaintenanceStoreDocument? maintDoc,
        NotificationQueryResponse notifications,
        GovernanceSettingsDto governance,
        IReadOnlyList<string> recentFailureLogs,
        string watchdogStatus,
        string? updaterExecutablePath = null,
        DateTimeOffset? utcNow = null)
    {
        var now = utcNow ?? DateTimeOffset.UtcNow;
        string desktopVersion = AppMetadata.Version;
        string workerVersion = string.IsNullOrWhiteSpace(workerStatus.Version) ? AppMetadata.Version : workerStatus.Version;
        string updaterVersion = ResolveUpdaterVersion(updaterExecutablePath);

        var baseSummaries = new List<string>();
        string frameworksSummary = "Base CS2 não configurada";
        if (!string.IsNullOrWhiteSpace(installRoot) && Installation.TryCreate(installRoot, out _) is { } inst)
        {
            var inspected = inst.InspectAsync().GetAwaiter().GetResult();
            string status = inspected.IsBaseVerified
                ? $"Verificada (Build {inspected.BuildId ?? "desconhecida"})"
                : (string.IsNullOrWhiteSpace(inspected.OperationStatus) ? "Incompleta / Pendente" : inspected.OperationStatus);
            baseSummaries.Add($"{inst.Root} · {status}");

            try
            {
                using var fwHttp = new HttpClient();
                var fwList = new FrameworkManagerService(fwHttp, new ExtensionHistoryStore()).InspectAsync(inst).GetAwaiter().GetResult();
                frameworksSummary = fwList.Count == 0
                    ? "Nenhum framework detetado"
                    : string.Join("; ", fwList.Select(f => $"{f.DisplayName}: {(f.IsInstalled ? (f.InstalledVersion ?? "Instalado") : "Não instalado")}"));
            }
            catch (Exception ex)
            {
                frameworksSummary = $"Erro a inspecionar frameworks: {ex.Message}";
            }
        }
        else
        {
            baseSummaries.Add("Nenhuma base CS2 configurada");
        }

        string diskSummary = ResolveDiskSummary(installRoot, profileDirectory);

        int activeMaint = maintDoc?.Queue.Count(q => q.State.IsInProgress()) ?? 0;
        int queuedMaint = maintDoc?.Queue.Count(q => q.State is MaintenanceOperationState.Pending or MaintenanceOperationState.WaitingForMaintenance or MaintenanceOperationState.Deferred) ?? 0;
        int pendingUpdates = componentDoc?.Components.Count(c => c.UpdatePending) ?? 0;
        string queuesSummary = $"Manutenção: {activeMaint} em curso, {queuedMaint} em fila · Atualizações pendentes: {pendingUpdates}";

        string distSummary = selfUpdateStatus is null
            ? "Canal oficial não inicializado"
            : $"{selfUpdateStatus.Channel} · {selfUpdateStatus.OfficialOriginLabel} · Política={selfUpdateStatus.Policy} · Assinatura={selfUpdateStatus.SignatureStatus}";

        var failures = new List<string>();
        foreach (var n in notifications.Items.Where(i => i.Category is NotificationCategory.Critical or NotificationCategory.Error).Take(10))
            failures.Add(SensitiveDataSanitizer.SanitizeText($"[{n.LastOccurrenceUtc.ToLocalTime():dd/MM HH:mm:ss}] [{n.Source}/{n.Category}] {n.Title} — {n.Description}"));

        foreach (var line in recentFailureLogs.TakeLast(10))
            failures.Add(SensitiveDataSanitizer.SanitizeText(line));

        var sb = new StringBuilder();
        sb.AppendLine($"=== CS2 Servers V2 — Diagnóstico Central (Sanitizado) ===");
        sb.AppendLine($"Gerado: {now.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"Versões: Desktop={desktopVersion} | Worker={workerVersion} | Updater={updaterVersion} | IPC=v{IpcProtocol.CurrentVersion}");
        sb.AppendLine($"Worker: Online={workerStatus.IsOnline} | PID={workerStatus.ProcessId} | Uptime={TimeSpan.FromSeconds(workerStatus.UptimeSeconds):dd\\.hh\\:mm\\:ss} | CPU={(workerStatus.CpuPercent?.ToString("F1", CultureInfo.InvariantCulture) ?? "N/D")}% | RAM={workerStatus.PrivateMemoryMb:F1} MiB");
        sb.AppendLine($"Watchdog: {watchdogStatus} | Arranque Windows: {(workerStatus.AutostartEnabled ? $"Ativo ({workerStatus.AutostartScope})" : "Desativado")}");
        sb.AppendLine($"Perfil de autonomia: {governance.SelectedProfile} | Notificações retidas: <= {governance.NotificationRetention.MaxRetainedNotifications} ({governance.NotificationRetention.RetentionDays} dias)");
        sb.AppendLine($"Alertas externos: {(governance.ExternalAlerts.Enabled ? governance.ExternalAlerts.ChannelType : "Desativado")} | Webhook: {governance.ExternalAlerts.MaskedWebhookDisplay ?? "Não configurado"}");
        sb.AppendLine($"Diretório de dados: {profileDirectory}");
        sb.AppendLine($"Bases CS2: {string.Join(" | ", baseSummaries)}");
        sb.AppendLine($"Espaço em disco: {diskSummary}");
        sb.AppendLine($"Frameworks: {frameworksSummary}");
        sb.AppendLine($"Filas/Atualizações: {queuesSummary}");
        sb.AppendLine($"Canal distribuição gestor: {distSummary}");
        sb.AppendLine("Serviços internos:");
        foreach (var svc in workerStatus.Services)
            sb.AppendLine($"  - {svc.ServiceName}: {svc.HealthState} ({svc.Summary})");
        if (failures.Count > 0)
        {
            sb.AppendLine("Falhas recentes (sanitizadas):");
            foreach (var f in failures)
                sb.AppendLine($"  - {f}");
        }
        else
        {
            sb.AppendLine("Falhas recentes: Nenhuma falha crítica ou de erro registada.");
        }

        string sanitizedText = SensitiveDataSanitizer.SanitizeText(sb.ToString());

        return new CentralDiagnosticsReportDto(
            GeneratedAtUtc: now,
            DesktopVersion: desktopVersion,
            WorkerVersion: workerVersion,
            UpdaterVersion: updaterVersion,
            IpcProtocolVersion: IpcProtocol.CurrentVersion,
            WorkerOnline: workerStatus.IsOnline,
            WatchdogStatus: watchdogStatus,
            AutostartStatus: workerStatus.AutostartEnabled ? $"Ativo ({workerStatus.AutostartScope})" : "Desativado",
            DataDirectory: profileDirectory,
            Cs2BasesSummary: baseSummaries,
            DiskSpaceSummary: diskSummary,
            FrameworksSummary: frameworksSummary,
            QueuesSummary: queuesSummary,
            DistributionChannelSummary: distSummary,
            WorkerServices: workerStatus.Services,
            RecentFailures: failures,
            SanitizedReportText: sanitizedText);
    }

    private static string ResolveUpdaterVersion(string? updaterPath)
    {
        try
        {
            string candidate = string.IsNullOrWhiteSpace(updaterPath)
                ? Path.Combine(AppContext.BaseDirectory, "CS2Servers.Updater.exe")
                : updaterPath;
            if (!File.Exists(candidate))
                return "Não encontrado";
            var fvi = FileVersionInfo.GetVersionInfo(candidate);
            return fvi.ProductVersion ?? fvi.FileVersion ?? "Presente";
        }
        catch
        {
            return "Desconhecido";
        }
    }

    private static string ResolveDiskSummary(string? installRoot, string profileDir)
    {
        string probe = !string.IsNullOrWhiteSpace(installRoot) ? installRoot : profileDir;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(probe));
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    double freeGiB = drive.AvailableFreeSpace / (1024d * 1024d * 1024d);
                    double totalGiB = drive.TotalSize / (1024d * 1024d * 1024d);
                    return string.Create(CultureInfo.InvariantCulture, $"{root} {freeGiB:F1} GiB livres de {totalGiB:F1} GiB");
                }
            }
        }
        catch { }
        return "Espaço em disco indisponível";
    }
}
