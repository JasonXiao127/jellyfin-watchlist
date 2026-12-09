using Jellyfin.Plugin.Watchlist.Models;
using Jellyfin.Plugin.Watchlist.Services;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Watchlist.Tests;

public sealed class WatchlistWorkQueueTests
{
    [Fact]
    public void TryEnqueue_OverCapacity_DropsCountsAndLogs()
    {
        var logger = new CapturingLogger<WatchlistWorkQueue>();
        var queue = new WatchlistWorkQueue(logger, capacity: 2);
        var userId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        Assert.True(queue.TryEnqueue(Event(userId, itemId, "first")));
        Assert.True(queue.TryEnqueue(Event(userId, itemId, "second")));
        Assert.False(queue.TryEnqueue(Event(userId, itemId, $"user {userId} item {itemId} third")));

        Assert.Equal(1, queue.DroppedCount);

        var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        var warning = Assert.Single(warnings);
        Assert.Contains("dropping", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(userId.ToString(), warning.Message);
        Assert.Contains(itemId.ToString(), warning.Message);
        Assert.Contains("third", warning.Message);
    }

    [Fact]
    public void StartupWork_IsNotEvictedByOverflow()
    {
        var logger = new CapturingLogger<WatchlistWorkQueue>();
        var queue = new WatchlistWorkQueue(logger, capacity: 2);
        var userId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        Assert.True(queue.TryEnqueue(WatchlistWorkItem.Startup(TimeSpan.FromSeconds(10))));
        for (var i = 0; i < 10; i++)
        {
            queue.TryEnqueue(Event(userId, itemId, $"event {i}"));
        }

        Assert.Equal(9, queue.DroppedCount);

        Assert.True(queue.Reader.TryRead(out var first));
        Assert.Equal(WatchlistWorkKind.Startup, first.Kind);
        Assert.Equal("startup scan", first.Description);
        Assert.Null(first.Change);

        Assert.True(queue.Reader.TryRead(out var second));
        Assert.Equal("event 0", second.Description);
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public void FullQueue_KeepsOldestQueuedItems()
    {
        var logger = new CapturingLogger<WatchlistWorkQueue>();
        var queue = new WatchlistWorkQueue(logger, capacity: 2);
        var userId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        Assert.True(queue.TryEnqueue(Event(userId, itemId, "first")));
        Assert.True(queue.TryEnqueue(Event(userId, itemId, "second")));
        Assert.False(queue.TryEnqueue(Event(userId, itemId, "third")));
        Assert.False(queue.TryEnqueue(Event(userId, itemId, "fourth")));

        Assert.Equal(2, queue.DroppedCount);

        Assert.True(queue.Reader.TryRead(out var first));
        Assert.Equal("first", first.Description);
        Assert.True(queue.Reader.TryRead(out var second));
        Assert.Equal("second", second.Description);
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public void StartupDrop_LogsAtError()
    {
        var logger = new CapturingLogger<WatchlistWorkQueue>();
        var queue = new WatchlistWorkQueue(logger, capacity: 1);

        Assert.True(queue.TryEnqueue(Event(Guid.NewGuid(), Guid.NewGuid(), "fills queue")));
        for (var i = 0; i < 10; i++)
        {
            queue.TryEnqueue(Event(Guid.NewGuid(), Guid.NewGuid(), $"overflow {i}"));
        }

        Assert.False(queue.TryEnqueue(WatchlistWorkItem.Startup(TimeSpan.FromSeconds(10))));

        Assert.Equal(11, queue.DroppedCount);
        var errors = logger.Entries.Where(entry => entry.Level == LogLevel.Error).ToList();
        var error = Assert.Single(errors);
        Assert.Contains("dropping", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Startup", error.Message);
    }

    [Fact]
    public void ParallelWriters_AcceptedPlusDroppedEqualsAttempts()
    {
        var logger = new CapturingLogger<WatchlistWorkQueue>();
        var queue = new WatchlistWorkQueue(logger, capacity: 100);
        var attempts = 0;
        var accepted = 0;

        Parallel.For(0, 8, _ =>
        {
            for (var i = 0; i < 250; i++)
            {
                Interlocked.Increment(ref attempts);
                if (queue.TryEnqueue(Event(Guid.NewGuid(), Guid.NewGuid(), $"event {i}")))
                {
                    Interlocked.Increment(ref accepted);
                }
            }
        });

        var drained = 0;
        while (queue.Reader.TryRead(out _))
        {
            drained++;
        }

        Assert.Equal(2000, attempts);
        Assert.Equal(accepted, drained);
        Assert.Equal(2000, accepted + queue.DroppedCount);
    }

    [Fact]
    public void Complete_ThenEnqueueReturnsFalseWithoutCountingDrop()
    {
        var logger = new CapturingLogger<WatchlistWorkQueue>();
        var queue = new WatchlistWorkQueue(logger, capacity: 10);

        Assert.True(queue.TryEnqueue(Event(Guid.NewGuid(), Guid.NewGuid(), "queued")));
        queue.Complete();

        Assert.False(queue.TryEnqueue(Event(Guid.NewGuid(), Guid.NewGuid(), "late")));
        Assert.Equal(0, queue.DroppedCount);
        Assert.True(queue.Reader.TryRead(out var item));
        Assert.Equal("queued", item.Description);
        Assert.False(queue.Reader.TryRead(out _));
    }

    private static WatchlistWorkItem Event(Guid userId, Guid itemId, string description)
    {
        return new WatchlistWorkItem(
            new UserDataChange(
                userId,
                itemId,
                WatchlistItemKind.Movie,
                Guid.Empty,
                Guid.Empty,
                IsFavorite: true,
                Played: false,
                UserDataSaveReason.UpdateUserRating),
            TimeSpan.Zero,
            WatchlistWorkKind.None,
            description);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<LogEntry> _entries = [];
        private readonly object _sync = new();

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_sync)
                {
                    return _entries.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_sync)
            {
                _entries.Add(new LogEntry(logLevel, formatter(state, exception)));
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    private readonly record struct LogEntry(LogLevel Level, string Message);
}
