using System.Text.Json;

namespace CS2Servers.Core.Integrations;

public sealed record MixCs2ProvisionResult(
    bool Provisioned,
    string? InstallationId,
    string? ApiUrl,
    string? SourceDescription);

/// <summary>
/// Supports one-shot private provisioning of MixCS2.pt credentials for new computers without
/// embedding any secret token inside source code, DLLs, executables, or public installers.
/// Imported tokens are stored immediately using Windows DPAPI (CurrentUser).
/// </summary>
public static class SiteCredentialProvisioningService
{
    public const string ProvisionFileName = "mixcs2-provision.json";
    public const string EnvTokenName = "CS2SERVERS_MIXCS2_PROVISION_TOKEN";
    public const string EnvInstallationIdName = "CS2SERVERS_MIXCS2_INSTALLATION_ID";
    public const string EnvApiUrlName = "CS2SERVERS_MIXCS2_API_URL";

    public static IReadOnlyList<string> GetDefaultCandidateFiles()
    {
        var list = new List<string>();
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData))
            list.Add(Path.Combine(programData, "CS2Servers", "V2", ProvisionFileName));
        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
            list.Add(Path.Combine(AppContext.BaseDirectory, ProvisionFileName));
        return list;
    }

    public static async Task<MixCs2ProvisionResult> TryProvisionAsync(
        SiteIntegrationStore store,
        string siteId,
        IReadOnlyList<string>? candidateFilesOverride = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        string? existing = await store.GetCredentialAsync(siteId, token).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(existing))
            return new MixCs2ProvisionResult(false, null, null, null);

        // 1. Optional private JSON provisioning file (placed once during admin deployment, never committed).
        var files = candidateFilesOverride ?? GetDefaultCandidateFiles();
        foreach (string path in files)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                continue;

            try
            {
                string raw = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
                using var jdoc = JsonDocument.Parse(raw);
                if (jdoc.RootElement.ValueKind != JsonValueKind.Object)
                    continue;

                string? parsedToken = ReadString(jdoc.RootElement, "token", "bearer_token", "bearerToken", "credential");
                string? parsedInstallId = ReadString(jdoc.RootElement, "installation_id", "installationId");
                string? parsedApiUrl = ReadString(jdoc.RootElement, "api_url", "apiUrl");
                bool deleteAfterImport = ReadBool(jdoc.RootElement, true, "delete_after_import", "deleteAfterImport");

                if (!string.IsNullOrWhiteSpace(parsedToken))
                {
                    await store.SetCredentialAsync(siteId, parsedToken.Trim(), token).ConfigureAwait(false);
                    if (deleteAfterImport)
                    {
                        try { File.Delete(path); } catch { }
                    }
                    return new MixCs2ProvisionResult(
                        true,
                        string.IsNullOrWhiteSpace(parsedInstallId) ? null : parsedInstallId.Trim(),
                        string.IsNullOrWhiteSpace(parsedApiUrl) ? null : parsedApiUrl.Trim(),
                        "ficheiro de provisionamento privado");
                }
            }
            catch { /* Invalid/unreadable provisioning file is ignored safely without leaking content. */ }
        }

        // 2. Optional one-shot environment variable provisioning (only when running without custom file override).
        if (candidateFilesOverride is null)
        {
            string? envToken = Environment.GetEnvironmentVariable(EnvTokenName);
            if (!string.IsNullOrWhiteSpace(envToken))
            {
                await store.SetCredentialAsync(siteId, envToken.Trim(), token).ConfigureAwait(false);
                string? envInstall = Environment.GetEnvironmentVariable(EnvInstallationIdName);
                string? envUrl = Environment.GetEnvironmentVariable(EnvApiUrlName);
                return new MixCs2ProvisionResult(
                    true,
                    string.IsNullOrWhiteSpace(envInstall) ? null : envInstall.Trim(),
                    string.IsNullOrWhiteSpace(envUrl) ? null : envUrl.Trim(),
                    "variável de ambiente de provisionamento");
            }
        }

        return new MixCs2ProvisionResult(false, null, null, null);
    }

    private static string? ReadString(JsonElement obj, params string[] names)
    {
        foreach (string name in names)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                    return prop.Value.GetString();
            }
        }
        return null;
    }

    private static bool ReadBool(JsonElement obj, bool defaultValue, params string[] names)
    {
        foreach (string name in names)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.True) return true;
                    if (prop.Value.ValueKind == JsonValueKind.False) return false;
                }
            }
        }
        return defaultValue;
    }
}
