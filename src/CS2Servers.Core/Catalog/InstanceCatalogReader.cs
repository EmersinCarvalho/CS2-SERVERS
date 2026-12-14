using System.Text.Json;

namespace CS2Servers.Core.Catalog;

public static class InstanceCatalogReader
{
    public static async Task<CatalogReadResult> ReadAsync(
        string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return ReadEntries(document.RootElement, cancellationToken);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(CatalogReadStatus.FileNotFound, [], []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(CatalogReadStatus.ReadError, [], []);
        }
        catch (JsonException)
        {
            return new(CatalogReadStatus.InvalidJson, [], []);
        }
    }

    private static CatalogReadResult ReadEntries(JsonElement root, CancellationToken cancellationToken)
    {
        if (root.ValueKind != JsonValueKind.Array)
            return new(CatalogReadStatus.InvalidFormat, [], []);
        if (root.GetArrayLength() == 0)
            return new(CatalogReadStatus.Empty, [], []);

        var instances = new List<CatalogInstance>();
        var diagnostics = new List<CatalogDiagnostic>();
        var acceptedIds = new Dictionary<string, int>(StringComparer.Ordinal);

        int index = 0;
        foreach (var entry in root.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var instance = CatalogEntryParser.Parse(entry, index, diagnostics);
            if (instance is not null)
            {
                if (acceptedIds.TryAdd(instance.Id, index))
                    instances.Add(instance);
                else
                    diagnostics.Add(new(index, "id", $"ID repetido da entrada [{acceptedIds[instance.Id]}]."));
            }
            index++;
        }

        var status = instances.Count == 0 ? CatalogReadStatus.AllEntriesRejected
            : diagnostics.Count > 0 ? CatalogReadStatus.Partial
            : CatalogReadStatus.Success;

        return new(status, instances.AsReadOnly(), diagnostics.AsReadOnly());
    }
}
