using System.Threading.Channels;
using Jellyfin.Plugin.Watchlist.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Watchlist.Services;

/// <summary>
/// The kind of background work queued for the watchlist worker.
/// </summary>
public enum WatchlistWorkKind
{
    /// <summary>A user data change.</summary>
    None = 0,

    /// <summary>A library item changed and baselines should be reconciled.</summary>
    LibraryChanged = 1,

    /// <summary>Plugin configuration changed and observations should be rebuilt.</summary>
    Reinitialize = 2,

    /// <summary>The startup scan.</summary>
    Startup = 3
}

/// <summary>
/// A single item of background work.
/// </summary>
/// <param name="Change">The user data change, when this is an event.</param>
/// <param name="Delay">The delay before the work runs.</param>
/// <param name="Kind">The kind of work.</param>
/// <param name="Description">Context for diagnostics when the item is dropped.</param>
public readonly record struct WatchlistWorkItem(
    UserDataChange? Change,
    TimeSpan Delay,
    WatchlistWorkKind Kind,
    string? Description = null)
{
    /// <summary>
    /// Creates the startup scan work item.
    /// </summary>
    /// <param name="delay">The delay before the scan runs.</param>
    /// <returns>The work item.</returns>
    public static WatchlistWorkItem Startup(TimeSpan delay) =>
        new(null, delay, WatchlistWorkKind.Startup, "startup scan");

    /// <summary>
    /// Creates the reinitialization work item.
    /// </summary>
    /// <param name="delay">The delay before the scan runs.</param>
    /// <returns>The work item.</returns>
    public static WatchlistWorkItem Reinitialize(TimeSpan delay) =>
        new(null, delay, WatchlistWorkKind.Reinitialize, "configuration changed");

    /// <summary>
    /// Creates the library-changed work item.
    /// </summary>
    /// <param name="delay">The delay before the scan runs.</param>
    /// <returns>The work item.</returns>
    public static WatchlistWorkItem LibraryChanged(TimeSpan delay) =>
        new(null, delay, WatchlistWorkKind.LibraryChanged, "library changed");
}

/// <summary>
/// A bounded work queue that counts and logs dropped items instead of
/// silently discarding them. New items are dropped when the queue is full;
/// queued work, including the startup scan, is never evicted.
/// </summary>
public sealed class WatchlistWorkQueue
{
    private readonly ILogger _logger;
    private readonly Channel<WatchlistWorkItem> _channel;

    // DropWrite reports a successful write even when it drops the new item,
    // so the drop callback flags the in-flight enqueue to return false.
    private readonly AsyncLocal<DropSignal?> _dropSignal = new();
    private long _droppedCount;

    /// <summary>
    /// Initializes a new instance of the <see cref="WatchlistWorkQueue"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="capacity">The maximum number of queued items.</param>
    public WatchlistWorkQueue(ILogger logger, int capacity = 5000)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        _logger = logger;
        _channel = Channel.CreateBounded<WatchlistWorkItem>(
            new BoundedChannelOptions(capacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropWrite
            },
            OnItemDropped);
    }

    /// <summary>
    /// Gets the reader for queued work.
    /// </summary>
    public ChannelReader<WatchlistWorkItem> Reader => _channel.Reader;

    /// <summary>
    /// Gets the number of items dropped because the queue was full.
    /// </summary>
    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    /// <summary>
    /// Attempts to enqueue work.
    /// </summary>
    /// <param name="item">The work item.</param>
    /// <returns>
    /// <see langword="true"/> when the item was queued; <see langword="false"/>
    /// when it was dropped because the queue was full or completed.
    /// </returns>
    public bool TryEnqueue(WatchlistWorkItem item)
    {
        var previousSignal = _dropSignal.Value;
        var signal = new DropSignal();
        _dropSignal.Value = signal;

        try
        {
            if (!_channel.Writer.TryWrite(item))
            {
                // The writer is completed; nothing was queued.
                return false;
            }

            return !signal.Dropped;
        }
        finally
        {
            _dropSignal.Value = previousSignal;
        }
    }

    /// <summary>
    /// Completes the queue so the reader drains and then finishes.
    /// </summary>
    public void Complete()
    {
        _channel.Writer.TryComplete();
    }

    private void OnItemDropped(WatchlistWorkItem item)
    {
        var dropped = Interlocked.Increment(ref _droppedCount);
        if (_dropSignal.Value is { } signal)
        {
            signal.Dropped = true;
        }

        // Always count drops. Startup loss is severe enough to log every time;
        // rate-limit repeated warnings to avoid flooding the log under load.
        var isStartup = item.Kind == WatchlistWorkKind.Startup;
        if (!isStartup && dropped != 1 && dropped % 100 != 0)
        {
            return;
        }

        var description = item.Description ?? "no description";
        if (isStartup)
        {
            _logger.LogError(
                "Watchlist: work queue full; dropping {Kind} work item ({Description}). Total dropped: {DroppedCount}.",
                item.Kind,
                description,
                dropped);
        }
        else
        {
            _logger.LogWarning(
                "Watchlist: work queue full; dropping {Kind} work item ({Description}). Total dropped: {DroppedCount}.",
                item.Kind,
                description,
                dropped);
        }
    }

    private sealed class DropSignal
    {
        public bool Dropped { get; set; }
    }
}
