using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace CS2Servers.Core.Observation;

public enum ObservationConfidence
{
    Unknown,
    Estimated,
    Confirmed
}

public sealed record PlayerCountObservation(
    int? Count,
    int MaxSlots,
    ObservationConfidence Confidence,
    string DisplayText);

public sealed record InstanceLogEntry(
    DateTimeOffset TimestampUtc,
    bool IsError,
    string Text)
{
    public string Formatted => $"[{TimestampUtc.LocalDateTime:HH:mm:ss}] {(IsError ? "[ERR] " : "")}{Text}";
}

public sealed record InstanceLogSnapshot(
    IReadOnlyList<InstanceLogEntry> Entries,
    long DroppedCount,
    long PausedHiddenCount,
    bool IsPaused);

public sealed partial class InstanceLogStore : IAsyncDisposable
{
    [GeneratedRegex(@"players\s*:\s*(\d+)\s+humans?(?:,\s*(\d+)\s+bots?)?", RegexOptions.IgnoreCase)]
    private static partial Regex StatusPlayersCountRegex();

    [GeneratedRegex(@"Loading map\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex LoadingMapRegex();

    [GeneratedRegex(@"\bconnected\b", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectedRegex();

    [GeneratedRegex(@"\b(?:disconnect(?:ed)?|dropped|left)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DisconnectedRegex();

    private readonly object sync = new();
    private readonly Queue<InstanceLogEntry> displayBuffer;
    private readonly int maxMemoryLines;
    private readonly int maxLineLength;
    private readonly Channel<string>? diskChannel;
    private readonly RotatingLogWriter? diskWriter;
    private readonly Task? diskTask;

    private long droppedCount;
    private long pausedHiddenCount;
    private int unseenCount;
    private bool isPaused;
    private bool hasChanges;
    private bool disposed;

    private int estimatedPlayers;
    private int? confirmedPlayers;
    private int? confirmedBots;
    private ObservationConfidence playerConfidence = ObservationConfidence.Unknown;
    private string? observedMap;
    private ObservationConfidence mapConfidence = ObservationConfidence.Unknown;

    public InstanceLogStore(
        string? logFilePath = null,
        int maxMemoryLines = 200,
        int maxDiskQueue = 1000,
        int maxLineLength = 4096,
        long maxDiskFileBytes = 10L * 1024 * 1024,
        int maxDiskFiles = 5)
    {
        if (maxMemoryLines < 1) throw new ArgumentOutOfRangeException(nameof(maxMemoryLines));
        this.maxMemoryLines = maxMemoryLines;
        this.maxLineLength = maxLineLength;
        displayBuffer = new Queue<InstanceLogEntry>(Math.Min(maxMemoryLines, 256));

        if (!string.IsNullOrWhiteSpace(logFilePath))
        {
            diskWriter = new RotatingLogWriter(logFilePath, maxDiskFileBytes, maxDiskFiles);
            diskChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(maxDiskQueue)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            }, _ => Interlocked.Increment(ref droppedCount));
            diskTask = Task.Run(DrainDiskAsync);
        }
    }

    public bool IsPaused
    {
        get { lock (sync) return isPaused; }
        set
        {
            lock (sync)
            {
                if (isPaused == value) return;
                isPaused = value;
                if (!value) pausedHiddenCount = 0;
                hasChanges = true;
            }
        }
    }

    public void Append(string rawLine, bool isError, DateTimeOffset? timestampUtc = null)
    {
        if (disposed) return;
        string clean = rawLine.Length > maxLineLength ? rawLine[..maxLineLength] : rawLine;
        var ts = timestampUtc ?? DateTimeOffset.UtcNow;
        var entry = new InstanceLogEntry(ts, isError, clean);

        lock (sync)
        {
            UpdatePlayerObservationLocked(clean);

            if (displayBuffer.Count >= maxMemoryLines)
            {
                displayBuffer.Dequeue();
                if (isPaused || unseenCount >= maxMemoryLines)
                    Interlocked.Increment(ref droppedCount);
            }
            displayBuffer.Enqueue(entry);

            if (isPaused)
                pausedHiddenCount++;
            else
            {
                unseenCount = Math.Min(maxMemoryLines, unseenCount + 1);
                hasChanges = true;
            }
        }

        diskChannel?.Writer.TryWrite(entry.Formatted);
    }

    public void ResetPlayerObservation()
    {
        lock (sync)
        {
            estimatedPlayers = 0;
            confirmedPlayers = null;
            confirmedBots = null;
            playerConfidence = ObservationConfidence.Unknown;
            observedMap = null;
            mapConfidence = ObservationConfidence.Unknown;
        }
    }

    public void UpdateConfirmedPlayerCount(int humans, int? bots = null)
    {
        lock (sync)
        {
            confirmedPlayers = Math.Max(0, humans);
            confirmedBots = bots.HasValue ? Math.Max(0, bots.Value) : confirmedBots;
            estimatedPlayers = confirmedPlayers.Value;
            playerConfidence = ObservationConfidence.Confirmed;
        }
    }

    public void UpdateConfirmedMap(string? mapName)
    {
        if (string.IsNullOrWhiteSpace(mapName)) return;
        lock (sync)
        {
            observedMap = mapName.Trim();
            mapConfidence = ObservationConfidence.Confirmed;
        }
    }

    public (string? Map, ObservationConfidence Confidence) GetMapObservation(bool isRunning)
    {
        lock (sync)
        {
            if (!isRunning || string.IsNullOrWhiteSpace(observedMap))
                return (null, ObservationConfidence.Unknown);
            return (observedMap, mapConfidence);
        }
    }

    public PlayerCountObservation GetPlayerObservation(int maxSlots, bool isRunning)
    {
        lock (sync)
        {
            if (!isRunning)
                return new PlayerCountObservation(null, maxSlots, ObservationConfidence.Unknown, $"Desconhecido (0–{maxSlots})");

            return playerConfidence switch
            {
                ObservationConfidence.Confirmed when confirmedPlayers is int c =>
                    new PlayerCountObservation(
                        c,
                        maxSlots,
                        ObservationConfidence.Confirmed,
                        confirmedBots is int b && b > 0
                            ? $"{c} / {maxSlots} (+{b} bot{(b == 1 ? "" : "s")}, confirmado)"
                            : $"{c} / {maxSlots} (confirmado)"),
                ObservationConfidence.Estimated =>
                    new PlayerCountObservation(estimatedPlayers, maxSlots, ObservationConfidence.Estimated, $"~{estimatedPlayers} / {maxSlots} (estimado)"),
                _ =>
                    new PlayerCountObservation(null, maxSlots, ObservationConfidence.Unknown, $"Desconhecido (0–{maxSlots})")
            };
        }
    }

    public void ClearDisplay()
    {
        lock (sync)
        {
            displayBuffer.Clear();
            pausedHiddenCount = 0;
            unseenCount = 0;
            Interlocked.Exchange(ref droppedCount, 0);
            hasChanges = true;
        }
    }

    public bool ConsumeChangedFlag()
    {
        lock (sync)
        {
            bool changed = hasChanges;
            hasChanges = false;
            if (!isPaused) unseenCount = 0;
            return changed;
        }
    }

    public InstanceLogSnapshot GetSnapshot(string? searchQuery = null)
    {
        lock (sync)
        {
            if (!isPaused) unseenCount = 0;
            string term = searchQuery?.Trim() ?? "";
            InstanceLogEntry[] items = term.Length == 0
                ? displayBuffer.ToArray()
                : displayBuffer.Where(e => e.Text.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();

            return new InstanceLogSnapshot(
                items,
                Interlocked.Read(ref droppedCount),
                pausedHiddenCount,
                isPaused);
        }
    }

    private void UpdatePlayerObservationLocked(string line)
    {
        var mapMatch = LoadingMapRegex().Match(line);
        if (mapMatch.Success)
        {
            observedMap = mapMatch.Groups[1].Value.Trim();
            mapConfidence = ObservationConfidence.Confirmed;
            return;
        }

        var statusMatch = StatusPlayersCountRegex().Match(line);
        if (statusMatch.Success && int.TryParse(statusMatch.Groups[1].Value, out int confirmed))
        {
            confirmedPlayers = confirmed;
            confirmedBots = statusMatch.Groups[2].Success && int.TryParse(statusMatch.Groups[2].Value, out int b) ? b : null;
            estimatedPlayers = confirmed;
            playerConfidence = ObservationConfidence.Confirmed;
            return;
        }

        // CS2 status prints "Client:  Disconnected" and network/GC diagnostics when no player left.
        if (line.StartsWith("Client:", StringComparison.OrdinalIgnoreCase)
            || line.Contains("GC Connection", StringComparison.OrdinalIgnoreCase)
            || line.Contains("SteamGameServer", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (DisconnectedRegex().IsMatch(line))
        {
            estimatedPlayers = Math.Max(0, estimatedPlayers - 1);
            if (playerConfidence == ObservationConfidence.Unknown)
                playerConfidence = ObservationConfidence.Estimated;
            else if (playerConfidence == ObservationConfidence.Confirmed && confirmedPlayers is int prev)
            {
                confirmedPlayers = Math.Max(0, prev - 1);
                playerConfidence = ObservationConfidence.Estimated;
            }
            return;
        }

        if (ConnectedRegex().IsMatch(line))
        {
            estimatedPlayers++;
            if (playerConfidence == ObservationConfidence.Unknown)
                playerConfidence = ObservationConfidence.Estimated;
            else if (playerConfidence == ObservationConfidence.Confirmed && confirmedPlayers is int prev)
            {
                confirmedPlayers = prev + 1;
                playerConfidence = ObservationConfidence.Estimated;
            }
        }
    }

    private async Task DrainDiskAsync()
    {
        if (diskChannel is null || diskWriter is null) return;
        await foreach (string line in diskChannel.Reader.ReadAllAsync())
        {
            try { diskWriter.WriteLine(line); }
            catch (IOException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        diskChannel?.Writer.TryComplete();
        if (diskTask is not null)
        {
            try { await diskTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }
        diskWriter?.Dispose();
    }
}
