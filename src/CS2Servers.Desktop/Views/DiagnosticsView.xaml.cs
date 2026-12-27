using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using CS2Servers.Contracts;
using Microsoft.Win32;

namespace CS2Servers.Desktop.Views;

public partial class DiagnosticsView : UserControl
{
    private CentralDiagnosticsReportDto? currentReport;

    public DiagnosticsView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => DiagKpiGrid.Columns = ActualWidth > 0 && ActualWidth < 560 ? 1 : 3;
    }

    public event Func<Task>? RefreshRequested;
    public event Action? CatalogDiagnosticsRequested;

    public void ApplyReport(CentralDiagnosticsReportDto? report, string? fallbackError = null)
    {
        currentReport = report;
        if (report is null)
        {
            DiagTimestampText.Text = string.IsNullOrWhiteSpace(fallbackError)
                ? "Diagnóstico indisponível (Worker desligado ou sem ligação)."
                : $"Diagnóstico indisponível: {fallbackError}";
            DiagVersionsText.Text = $"Desktop v{CS2Servers.Core.AppMetadata.Version} · Worker: Desconhecido";
            DiagWorkerWatchdogText.Text = "Worker offline / sem dados";
            DiagStorageQueuesText.Text = $"Perfis: {CS2Servers.Core.AppMetadata.GetProfileDirectory()}";
            DiagReportTextBox.Text = fallbackError ?? "Sem relatório disponível enquanto o Worker estiver offline.";
            return;
        }

        DiagTimestampText.Text = $"Gerado às {report.GeneratedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} · IPC v{report.IpcProtocolVersion}";
        DiagVersionsText.Text = $"Desktop v{report.DesktopVersion} · Worker v{report.WorkerVersion} · Updater v{report.UpdaterVersion}";
        DiagWorkerWatchdogText.Text = $"{(report.WorkerOnline ? "Worker online" : "Worker offline")} · Watchdog: {report.WatchdogStatus} · Arranque: {report.AutostartStatus}";
        DiagStorageQueuesText.Text = $"{report.DiskSpaceSummary} · {report.QueuesSummary} · {report.DistributionChannelSummary}";
        DiagReportTextBox.Text = report.SanitizedReportText;
        DiagStatusFeedbackText.Text = "";
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (RefreshRequested is null) return;
        RefreshDiagBtn.IsEnabled = false;
        DiagStatusFeedbackText.Text = "A recolher diagnósticos centrais...";
        try
        {
            await RefreshRequested.Invoke();
        }
        finally
        {
            RefreshDiagBtn.IsEnabled = true;
        }
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        string text = currentReport?.SanitizedReportText ?? DiagReportTextBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(text)) return;
        Clipboard.SetText(text);
        DiagStatusFeedbackText.Text = "Relatório sanitizado copiado para a área de transferência.";
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        string text = currentReport?.SanitizedReportText ?? DiagReportTextBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(text)) return;

        var dlg = new SaveFileDialog
        {
            Title = "Exportar diagnóstico sanitizado",
            Filter = "Texto (*.txt)|*.txt",
            FileName = $"cs2servers-diagnostico-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            AddToRecent = false
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, text, Encoding.UTF8);
            DiagStatusFeedbackText.Text = $"Relatório guardado em {Path.GetFileName(dlg.FileName)}.";
        }
    }

    private void OnCatalogClick(object sender, RoutedEventArgs e) => CatalogDiagnosticsRequested?.Invoke();
}
