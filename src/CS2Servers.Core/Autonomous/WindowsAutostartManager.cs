using System.Security.Principal;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Autonomous;

public sealed record AutostartStatusResult(
    bool IsEnabled,
    string Scope,
    string Mechanism,
    string TaskOrEntryName,
    string Detail);

public sealed record AutostartInspectionResult(
    bool IsEnabled,
    string? RegisteredCommand,
    string? RegisteredExecutablePath,
    bool PointsToCurrentExecutable,
    IReadOnlyList<string> DuplicateEntryNames,
    string Detail);

public sealed class WindowsAutostartManager
{
#if UI_PREVIEW
    public const string DefaultTaskName = "CS2ServersV2_UiPreview_Worker_Autostart";
#else
    public const string DefaultTaskName = "CS2ServersV2_Worker_Autostart";
#endif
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

    public async Task<AutostartInspectionResult> InspectAsync(
        string expectedWorkerExePath,
        string? customTaskName = null,
        CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows())
            return new AutostartInspectionResult(false, null, null, false, [], "Sistema não Windows.");

        string entryName = ResolveEffectiveTaskName(customTaskName);
        string fullExpected = Path.GetFullPath(expectedWorkerExePath);
        var lines = new List<string>();
        int code = await runner.RunAsync(
            "reg.exe",
            Environment.SystemDirectory,
            ["query", RunRegistryKeyPath],
            lines.Add,
            token).ConfigureAwait(false);

        if (code != 0)
            return new AutostartInspectionResult(false, null, null, false, [], "Arranque automático desativado.");

        string? registeredCmd = null;
        var duplicates = new List<string>();
        foreach (string rawLine in lines)
        {
            var (name, value) = ParseRegQueryLine(rawLine);
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value))
                continue;

            if (string.Equals(name, entryName, StringComparison.OrdinalIgnoreCase))
            {
                registeredCmd = value;
            }
            else if (name.StartsWith("CS2ServersV2", StringComparison.OrdinalIgnoreCase) &&
                     value.Contains("CS2Servers.Worker.exe", StringComparison.OrdinalIgnoreCase))
            {
                duplicates.Add(name);
            }
        }

        string? regExe = ExtractExecutableFromCommand(registeredCmd);
        bool pointsToCurrent = !string.IsNullOrWhiteSpace(regExe) &&
                               string.Equals(Path.GetFullPath(regExe), fullExpected, StringComparison.OrdinalIgnoreCase);
        bool enabled = !string.IsNullOrWhiteSpace(registeredCmd);

        string detail = !enabled
            ? (duplicates.Count > 0 ? $"Entradas duplicadas encontradas: {string.Join(", ", duplicates)}." : "Arranque automático desativado.")
            : pointsToCurrent && duplicates.Count == 0
                ? "Arranque automático aponta corretamente para o executável instalado."
                : !pointsToCurrent
                    ? $"Arranque automático aponta para '{regExe ?? "desconhecido"}' (esperado '{fullExpected}')."
                    : $"Entradas duplicadas encontradas: {string.Join(", ", duplicates)}.";

        return new AutostartInspectionResult(enabled, registeredCmd, regExe, pointsToCurrent, duplicates, detail);
    }

    public async Task<AutostartStatusResult> ReconcileExecutablePathAsync(
        string currentWorkerExePath,
        string profileDirectory,
        bool shouldBeEnabled,
        string? customTaskName = null,
        CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows())
            return new AutostartStatusResult(false, LogonScopeDescription, "Indisponível", ResolveEffectiveTaskName(customTaskName), "Sistema não Windows.");

        string entryName = ResolveEffectiveTaskName(customTaskName);
        var inspection = await InspectAsync(currentWorkerExePath, entryName, token).ConfigureAwait(false);

        foreach (string dup in inspection.DuplicateEntryNames)
        {
            await runner.RunAsync(
                "reg.exe",
                Environment.SystemDirectory,
                ["delete", RunRegistryKeyPath, "/v", dup, "/f"],
                _ => { },
                token).ConfigureAwait(false);
        }

        bool mustEnable = shouldBeEnabled || inspection.IsEnabled || inspection.DuplicateEntryNames.Count > 0;
        if (!mustEnable)
        {
            return new AutostartStatusResult(
                false,
                LogonScopeDescription,
                AutostartMechanismLabel,
                entryName,
                "Arranque automático permanece desativado.");
        }

        if (inspection.IsEnabled && inspection.PointsToCurrentExecutable && inspection.DuplicateEntryNames.Count == 0)
        {
            return new AutostartStatusResult(
                true,
                LogonScopeDescription,
                AutostartMechanismLabel,
                entryName,
                "Referência de arranque automático já alinhada sem duplicados.");
        }

        return await EnableAsync(currentWorkerExePath, profileDirectory, entryName, token).ConfigureAwait(false);
    }

    private static (string? Name, string? Value) ParseRegQueryLine(string line)
    {
        string trimmed = line.Trim();
        int marker = trimmed.IndexOf("REG_SZ", StringComparison.OrdinalIgnoreCase);
        if (marker <= 0) return (null, null);
        string name = trimmed[..marker].Trim();
        string value = trimmed[(marker + 6)..].Trim();
        return (name, value);
    }

    private static string? ExtractExecutableFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1) return trimmed[1..endQuote];
        }
        int space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }
}
