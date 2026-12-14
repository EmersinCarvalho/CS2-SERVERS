namespace CS2Servers.Core.Catalog;

public enum CatalogReadStatus
{
    Success,
    Empty,
    Partial,
    AllEntriesRejected,
    FileNotFound,
    ReadError,
    InvalidJson,
    InvalidFormat
}

// EntryIndex is the zero-based position in the original array, before filtering.
public sealed record CatalogDiagnostic(int EntryIndex, string Field, string Message);

public sealed record CatalogReadResult(
    CatalogReadStatus Status,
    IReadOnlyList<CatalogInstance> Instances,
    IReadOnlyList<CatalogDiagnostic> Diagnostics);
