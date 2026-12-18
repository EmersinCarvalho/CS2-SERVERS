using System.Security.Principal;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Autonomous;

public sealed record AutostartStatusResult(
    bool IsEnabled,
    string Scope,
    string Mechanism,
    string TaskOrEntryName,
    string Detail);

public sealed class WindowsAutostartManager
{
    public const string DefaultTaskName = "CS2ServersV2_Worker_Autostart";
    public const string RunRegistryKeyPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    public const string LogonScopeDescription = "Após início de sessão Windows (CurrentUser, sem privilégios administrativos)";
    public const string AutostartMechanismLabel = @"Windows Registry Run (HKCU\...\Run, CurrentUser sem admin)";

    private readonly IProcessRunner runner;

    public WindowsAutostartManager(IProcessRunner? processRunner = null)
    {
        runner = processRunner ?? new ProcessRunner();
    }

    public static string ResolveEffectiveTaskName(string? customTaskName) =>
        string.IsNullOrWhiteSpace(customTaskName) ? DefaultTaskName : customTaskName.Trim();

    public async Task<AutostartStatusResult> GetStatusAsync(
        string? customTaskName = null,
        CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows())
            return new AutostartStatusResult(false, LogonScopeDescription, "Indisponível", ResolveEffectiveTaskName(customTaskName), "Sistema não Windows.");

        string entryName = ResolveEffectiveTaskName(customTaskName);
        var lines = new List<string>();
        int code = await runner.RunAsync(
            "reg.exe",
            Environment.SystemDirectory,
            ["query", RunRegistryKeyPath, "/v", entryName],
            lines.Add,
            token).ConfigureAwait(false);

        bool enabled = code == 0;
        return new AutostartStatusResult(
            enabled,
            LogonScopeDescription,
            AutostartMechanismLabel,
            entryName,
            enabled ? "Entrada por utilizador registada para arranque ao iniciar sessão." : "Arranque automático desativado.");
    }

    public async Task<AutostartStatusResult> EnableAsync(
        string workerExePath,
        string profileDirectory,
        string? customTaskName = null,
        CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Arranque automático suportado apenas em Windows.");

        string fullExe = Path.GetFullPath(workerExePath);
        if (!File.Exists(fullExe))
            throw new FileNotFoundException("Executável CS2Servers.Worker.exe não encontrado.", fullExe);

        string entryName = ResolveEffectiveTaskName(customTaskName);
        string fullDataDir = Path.GetFullPath(profileDirectory);
        string commandArg = $"\"{fullExe}\" --watchdog --data-dir \"{fullDataDir}\"";
        string account = WindowsIdentity.GetCurrent().Name;

        var errLines = new List<string>();
        int code = await runner.RunAsync(
            "reg.exe",
            Environment.SystemDirectory,
            [
                "add",
                RunRegistryKeyPath,
                "/v", entryName,
                "/t", "REG_SZ",
                "/d", commandArg,
                "/f"
            ],
            errLines.Add,
            token).ConfigureAwait(false);

        if (code != 0)
            throw new IOException($"Falha ao registar arranque automático '{entryName}' (código {code}): {string.Join(' ', errLines)}");

        return new AutostartStatusResult(
            true,
            LogonScopeDescription,
            AutostartMechanismLabel,
            entryName,
            $"Registado para {account} em {RunRegistryKeyPath} sem privilégios administrativos (depende de início de sessão Windows).");
    }

    public async Task<AutostartStatusResult> DisableAsync(
        string? customTaskName = null,
        CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows())
            return new AutostartStatusResult(false, LogonScopeDescription, "Indisponível", ResolveEffectiveTaskName(customTaskName), "Sistema não Windows.");

        string entryName = ResolveEffectiveTaskName(customTaskName);
        int code = await runner.RunAsync(
            "reg.exe",
            Environment.SystemDirectory,
            ["delete", RunRegistryKeyPath, "/v", entryName, "/f"],
            _ => { },
            token).ConfigureAwait(false);

        return new AutostartStatusResult(
            false,
            LogonScopeDescription,
            AutostartMechanismLabel,
            entryName,
            code == 0 ? "Entrada de arranque automático removida." : "Entrada já se encontrava removida.");
    }
}
