using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using CS2Servers.Core;
using CS2Servers.Core.Backups;

namespace CS2Servers.Desktop;

public partial class App : Application
{
    private const long MaxCrashLogBytes = 256L * 1024;
    private static readonly object CrashLogSync = new();
    private Mutex? runningMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        runningMutex = new Mutex(false, AppMetadata.RunningMutexName);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        runningMutex?.Dispose();
        runningMutex = null;
        base.OnExit(e);
    }

    internal static string CrashLogPath => Path.Combine(AppMetadata.GetProfileDirectory(), "crash.log");

    internal static string SanitizeDiagnosticText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return BackupCrypto.SanitizeLogOrHistoryForPortableExport(text);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog("Dispatcher", e.Exception);
        e.Handled = true;
        string summary = SanitizeDiagnosticText(e.Exception.Message);
        MessageBox.Show(
            $"Ocorreu um erro inesperado na interface:\n{summary}\n\nOs detalhes técnicos foram registados em crash.log (sem credenciais).",
            "CS2 Server Manager V2",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private static void OnDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            WriteCrashLog("AppDomain", ex);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("TaskScheduler", e.Exception);
        e.SetObserved();
    }

    private static void WriteCrashLog(string source, Exception ex)
    {
        try
        {
            string path = CrashLogPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string safeBody = SanitizeDiagnosticText(ex.ToString());
            string entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex.GetType().Name}: {safeBody}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
            lock (CrashLogSync)
            {
                if (File.Exists(path) && new FileInfo(path).Length > MaxCrashLogBytes)
                    File.Move(path, path + ".bak", overwrite: true);
                File.AppendAllText(path, entry);
            }
        }
        catch { }
    }
}
