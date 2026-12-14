namespace CS2Servers.Core.Maps;

public enum MapOrigin
{
    Official,
    Custom,
    Workshop
}

public enum MapAvailability
{
    Available,
    PendingDownload,
    Downloading,
    Unavailable
}

public sealed record Cs2MapEntry(
    string Id,
    string Name,
    string FileName,
    string? FullPath,
    MapOrigin Origin,
    MapAvailability Availability,
    long SizeBytes,
    string? WorkshopId,
    string? Author,
    string? ThumbnailUrl)
{
    public bool IsRemovable => Origin is MapOrigin.Custom or MapOrigin.Workshop;
    public string OriginLabel => Origin switch
    {
        MapOrigin.Official => "Oficial",
        MapOrigin.Custom => "Personalizado",
        MapOrigin.Workshop => "Workshop",
        _ => "Desconhecido"
    };

    public string AvailabilityLabel => Availability switch
    {
        MapAvailability.Available => "Disponível",
        MapAvailability.PendingDownload => "Por transferir",
        MapAvailability.Downloading => "A transferir",
        _ => "Indisponível"
    };

    public string SizeLabel => SizeBytes > 0
        ? $"{SizeBytes / (1024.0 * 1024.0):F1} MiB"
        : "Desconhecido";
}

public sealed record WorkshopItemMetadata(
    string WorkshopId,
    string Title,
    string Author,
    string? ThumbnailUrl,
    long FileSizeBytes,
    DateTimeOffset? UpdatedAtUtc,
    bool IsCollection,
    IReadOnlyList<string> ChildrenIds,
    int AppId);

public enum WorkshopOperationState
{
    Idle,
    FetchingMetadata,
    Downloading,
    Completed,
    Cancelled,
    Failed
}

public sealed record WorkshopOperationProgress(
    string WorkshopId,
    WorkshopOperationState State,
    string Message,
    double? Percent);

public sealed record InstanceMapRotation(
    string InstanceId,
    string InitialMap,
    IReadOnlyList<string> Maps,
    string? WorkshopCollectionId,
    bool AutoAdvance);
