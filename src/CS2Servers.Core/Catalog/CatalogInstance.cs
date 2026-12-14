namespace CS2Servers.Core.Catalog;

public enum OperationalState
{
    Unknown
}

public sealed record CatalogInstance(
    string Id,
    string Name,
    string Hostname,
    string Map,
    string GameMode,
    int Port,
    int MaxPlayers,
    int Tickrate,
    bool StartAutomatically,
    IReadOnlyList<string> WorkshopAddonIds,
    bool WorkshopForceDownload)
{
    public OperationalState State => OperationalState.Unknown;
}
