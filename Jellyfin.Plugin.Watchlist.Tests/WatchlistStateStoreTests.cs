using Jellyfin.Plugin.Watchlist.Logic;
using Jellyfin.Plugin.Watchlist.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Watchlist.Tests;

public sealed class WatchlistStateStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "jellyfin-watchlist-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void State_RoundTripsAcrossInstances()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var first = CreateStore();
        first.EnsureOptions("A");
        first.SetMoviePlayed(userId, movieId, true);
        first.SetSeriesObservation(userId, seriesId, new SeriesObservation(true, 12, 3, "FP"));
        first.Save();

        var second = CreateStore();
        second.EnsureOptions("A");

        Assert.True(second.GetMoviePlayed(userId, movieId));
        var series = second.GetSeriesObservation(userId, seriesId);
        Assert.NotNull(series);
        Assert.True(series.Complete);
        Assert.Equal(12, series.EpisodeCount);
        Assert.Equal(3, series.LatestSeasonNumber);
        Assert.Equal("FP", series.ContentFingerprint);
    }

    [Fact]
    public void EnsureOptions_ClearsStateWhenSignatureChanges()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("A");
        store.SetSeriesObservation(userId, seriesId, new SeriesObservation(false, 10, 2));
        store.Save();

        store.EnsureOptions("B");

        Assert.Null(store.GetSeriesObservation(userId, seriesId));
    }

    [Fact]
    public void EnsureOptions_KeepsStateForSameSignature()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("A");
        store.SetSeriesObservation(userId, seriesId, new SeriesObservation(false, 10, 2));
        store.EnsureOptions("A");

        Assert.NotNull(store.GetSeriesObservation(userId, seriesId));
    }

    [Fact]
    public void PruneUser_RemovesItemsThatAreNoLongerFavorites()
    {
        var userId = Guid.NewGuid();
        var keepMovie = Guid.NewGuid();
        var removeMovie = Guid.NewGuid();
        var keepSeries = Guid.NewGuid();
        var removeSeries = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("A");
        store.SetMoviePlayed(userId, keepMovie, false);
        store.SetMoviePlayed(userId, removeMovie, false);
        store.SetSeriesObservation(userId, keepSeries, new SeriesObservation(false, 5, 1));
        store.SetSeriesObservation(userId, removeSeries, new SeriesObservation(false, 5, 1));

        store.PruneUser(
            userId,
            new HashSet<Guid> { keepMovie },
            new HashSet<Guid> { keepSeries });

        Assert.NotNull(store.GetMoviePlayed(userId, keepMovie));
        Assert.Null(store.GetMoviePlayed(userId, removeMovie));
        Assert.NotNull(store.GetSeriesObservation(userId, keepSeries));
        Assert.Null(store.GetSeriesObservation(userId, removeSeries));
    }

    [Fact]
    public void PruneUsers_RemovesObservationsForDeletedUsers()
    {
        var keepUser = Guid.NewGuid();
        var deletedUser = Guid.NewGuid();
        var keepMovie = Guid.NewGuid();
        var deletedMovie = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("A");
        store.SetMoviePlayed(keepUser, keepMovie, true);
        store.SetMoviePlayed(deletedUser, deletedMovie, true);

        store.PruneUsers(new HashSet<Guid> { keepUser });

        Assert.True(store.GetMoviePlayed(keepUser, keepMovie));
        Assert.Null(store.GetMoviePlayed(deletedUser, deletedMovie));
    }

    [Fact]
    public void PruneUsers_EmptyList_DoesNotWipeState()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("A");
        store.SetMoviePlayed(userId, movieId, true);

        store.PruneUsers(new HashSet<Guid>());

        Assert.True(store.GetMoviePlayed(userId, movieId));
    }

    [Fact]
    public void StateFileWithNullValues_IsNormalized()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var keepMovie = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var userKey = userId.ToString("N");

        Directory.CreateDirectory(Path.Combine(_root, "watchlist"));
        File.WriteAllText(
            Path.Combine(_root, "watchlist", "state.json"),
            $$"""
            {
              "SchemaVersion": 1,
              "OptionsSignature": "A",
              "Users": {
                "{{userKey}}": {
                  "Movies": {
                    "{{movieId:N}}": null,
                    "{{keepMovie:N}}": { "Played": true }
                  },
                  "Series": {
                    "{{seriesId:N}}": null
                  }
                }
              }
            }
            """);

        var store = CreateStore();
        store.EnsureOptions("A");

        Assert.Null(store.GetMoviePlayed(userId, movieId));
        Assert.True(store.GetMoviePlayed(userId, keepMovie));
        Assert.Null(store.GetSeriesObservation(userId, seriesId));

        // A save after normalization must not throw and must keep the valid entry.
        store.Save();
        Assert.True(store.GetMoviePlayed(userId, keepMovie));
    }

    [Fact]
    public void RemoveItem_RemovesMovieAndSeriesObservations()
    {
        var userId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("A");
        store.SetMoviePlayed(userId, itemId, true);
        store.SetSeriesObservation(userId, itemId, new SeriesObservation(true, 1, 1));

        store.RemoveItem(userId, itemId);

        Assert.Null(store.GetMoviePlayed(userId, itemId));
        Assert.Null(store.GetSeriesObservation(userId, itemId));
    }

    [Fact]
    public void StateFileWithNullCollections_IsNormalized()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var userKey = userId.ToString("N");

        Directory.CreateDirectory(Path.Combine(_root, "watchlist"));
        File.WriteAllText(
            Path.Combine(_root, "watchlist", "state.json"),
            $$"""
            {
              "SchemaVersion": 1,
              "OptionsSignature": "A",
              "Users": {
                "{{userKey}}": {
                  "Movies": null,
                  "Series": null
                }
              }
            }
            """);

        var store = CreateStore();
        store.EnsureOptions("A");
        store.SetMoviePlayed(userId, movieId, true);
        store.Save();

        Assert.True(store.GetMoviePlayed(userId, movieId));
    }

    [Fact]
    public void CorruptStateFile_StartsFreshAndCanBeSaved()
    {
        Directory.CreateDirectory(Path.Combine(_root, "watchlist"));
        File.WriteAllText(Path.Combine(_root, "watchlist", "state.json"), "{not valid json");

        var store = CreateStore();
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();

        store.EnsureOptions("A");
        Assert.Null(store.GetMoviePlayed(userId, movieId));

        store.SetMoviePlayed(userId, movieId, true);
        store.Save();

        var reloaded = CreateStore();
        reloaded.EnsureOptions("A");
        Assert.True(reloaded.GetMoviePlayed(userId, movieId));
    }

    [Fact]
    public void EnsureOptions_PreservesMoviesWhenSeriesRulesChange()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("EndedAndFullyWatched|True|False");
        store.SetMoviePlayed(userId, movieId, false);
        store.SetSeriesObservation(userId, seriesId, new SeriesObservation(false, 10, 2));
        store.Save();

        store.EnsureOptions("CaughtUp|True|False");

        Assert.False(store.GetMoviePlayed(userId, movieId));
        Assert.Null(store.GetSeriesObservation(userId, seriesId));
    }

    [Fact]
    public void PruneUser_EmptyFavorites_DoesNotWipeState()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("A");
        store.SetMoviePlayed(userId, movieId, false);
        store.SetSeriesObservation(userId, seriesId, new SeriesObservation(false, 5, 1));

        store.PruneUser(userId, new HashSet<Guid>(), new HashSet<Guid>());

        Assert.NotNull(store.GetMoviePlayed(userId, movieId));
        Assert.NotNull(store.GetSeriesObservation(userId, seriesId));
    }

    [Fact]
    public void CorruptStateFile_BackupContainsOriginalContent()
    {
        const string corrupt = "{not valid json";

        Directory.CreateDirectory(Path.Combine(_root, "watchlist"));
        var dir = Path.Combine(_root, "watchlist");
        File.WriteAllText(Path.Combine(dir, "state.json"), corrupt);

        var store = CreateStore();
        store.EnsureOptions("A");

        var backups = Directory.GetFiles(dir, "state.json.corrupt-*");
        Assert.Single(backups);
        Assert.Equal(corrupt, File.ReadAllText(backups[0]));
    }

    [Fact]
    public void Save_WhenTargetIsDirectory_ReturnsFalseAndCleansTempFile()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var dir = Path.Combine(_root, "watchlist");

        var store = CreateStore();
        store.SetMoviePlayed(userId, movieId, true);
        Assert.True(store.Save());

        // Replace the state file with a directory after a successful save:
        // state is already loaded, so the next Save must fail at write time.
        var statePath = Path.Combine(dir, "state.json");
        File.Delete(statePath);
        Directory.CreateDirectory(statePath);

        var saved = store.Save();

        Assert.False(saved);
        Assert.False(File.Exists(Path.Combine(dir, "state.json.tmp")));
        Assert.True(store.GetMoviePlayed(userId, movieId));
    }

    [Fact]
    public void Save_WhenTargetIsDirectory_LogsFailure()
    {
        var dir = Path.Combine(_root, "watchlist");
        var logger = new RecordingLogger<WatchlistStateStore>();
        var store = new WatchlistStateStore(_root, logger);
        store.SetMoviePlayed(Guid.NewGuid(), Guid.NewGuid(), true);
        Assert.True(store.Save());

        var statePath = Path.Combine(dir, "state.json");
        File.Delete(statePath);
        Directory.CreateDirectory(statePath);
        logger.Messages.Clear();

        var saved = store.Save();

        Assert.False(saved);
        Assert.Contains(
            logger.Messages,
            message => message.Contains("failed to save state", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Save_OnWritablePath_ReturnsTrue()
    {
        var store = CreateStore();
        store.EnsureOptions("A");

        Assert.True(store.Save());
        Assert.True(File.Exists(Path.Combine(_root, "watchlist", "state.json")));
    }

    [Fact]
    public void PruneExpiredTombstones_RemovesOldButKeepsRecentAndPendingReset()
    {
        var userId = Guid.NewGuid();
        var oldId = Guid.NewGuid();
        var recentId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();
        var userKey = userId.ToString("N");
        var now = new DateTime(2026, 10, 21, 0, 0, 0, DateTimeKind.Utc);
        var recent = now.AddDays(-1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        Directory.CreateDirectory(Path.Combine(_root, "watchlist"));
        File.WriteAllText(
            Path.Combine(_root, "watchlist", "state.json"),
            $$"""
            {
              "SchemaVersion": 2,
              "OptionsSignature": "A",
              "Users": {
                "{{userKey}}": {
                  "Removed": {
                    "{{oldId:N}}": {
                      "Kind": "Movie",
                      "RemovedAt": "2020-01-01T00:00:00Z",
                      "PendingReset": false
                    },
                    "{{recentId:N}}": {
                      "Kind": "Series",
                      "RemovedAt": "{{recent}}",
                      "PendingReset": false
                    },
                    "{{pendingId:N}}": {
                      "Kind": "Season",
                      "RemovedAt": "2020-01-01T00:00:00Z",
                      "PendingReset": true
                    }
                  }
                }
              }
            }
            """);

        var store = CreateStore();
        store.EnsureOptions("A");

        var pruned = store.PruneExpiredTombstones(userId, now);

        Assert.Equal(1, pruned);
        Assert.Null(store.GetRemoved(userId, oldId));
        Assert.NotNull(store.GetRemoved(userId, recentId));
        var pending = store.GetRemoved(userId, pendingId);
        Assert.NotNull(pending);
        Assert.True(pending.PendingReset);
    }

    [Fact]
    public void RemoveDeletedItem_ClearsTombstone_RemoveItemKeepsIt()
    {
        var userId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("A");
        store.SetRemoved(userId, itemId, "Movie");
        store.RemoveItem(userId, itemId);
        Assert.NotNull(store.GetRemoved(userId, itemId));

        store.RemoveDeletedItem(userId, itemId);
        Assert.Null(store.GetRemoved(userId, itemId));
    }

    [Fact]
    public void RemoveMethods_ReturnTrueOnlyWhenSomethingWasRemoved()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var sharedId = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("A");

        // Absent entries report false, including unknown users.
        Assert.False(store.RemoveMovie(userId, movieId));
        Assert.False(store.RemoveSeries(userId, seriesId));
        Assert.False(store.RemoveSeason(userId, seasonId));
        Assert.False(store.RemoveItem(userId, itemId));
        Assert.False(store.RemoveDeletedItem(userId, itemId));
        Assert.False(store.RemoveRemoved(userId, itemId));
        Assert.False(store.RemoveMovie(Guid.NewGuid(), movieId));

        store.SetMoviePlayed(userId, movieId, true);
        Assert.True(store.RemoveMovie(userId, movieId));
        Assert.False(store.RemoveMovie(userId, movieId));

        store.SetSeriesObservation(userId, seriesId, new SeriesObservation(true, 1, 1));
        Assert.True(store.RemoveSeries(userId, seriesId));
        Assert.False(store.RemoveSeries(userId, seriesId));

        store.SetSeasonObservation(userId, seasonId, new SeasonObservation(true, 1, 1));
        Assert.True(store.RemoveSeason(userId, seasonId));
        Assert.False(store.RemoveSeason(userId, seasonId));

        // RemoveItem clears every observation kind for the id but preserves tombstones.
        store.SetMoviePlayed(userId, sharedId, true);
        store.SetSeriesObservation(userId, sharedId, new SeriesObservation(true, 1, 1));
        store.SetSeasonObservation(userId, sharedId, new SeasonObservation(true, 1, 1));
        store.SetRemoved(userId, sharedId, "Movie");
        Assert.True(store.RemoveItem(userId, sharedId));
        Assert.False(store.RemoveItem(userId, sharedId));
        Assert.NotNull(store.GetRemoved(userId, sharedId));

        // RemoveDeletedItem also clears the tombstone and reports that removal.
        Assert.True(store.RemoveDeletedItem(userId, sharedId));
        Assert.Null(store.GetRemoved(userId, sharedId));
        Assert.False(store.RemoveDeletedItem(userId, sharedId));

        store.SetRemoved(userId, itemId, "Series");
        Assert.True(store.RemoveRemoved(userId, itemId));
        Assert.False(store.RemoveRemoved(userId, itemId));
    }

    [Fact]
    public void RemoveUser_RemovesAllObservationsAndTombstones()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var store = CreateStore();
        store.EnsureOptions("A");
        store.SetMoviePlayed(userId, movieId, true);
        store.SetSeriesObservation(userId, seriesId, new SeriesObservation(true, 3, 1));
        store.SetRemoved(userId, movieId, "Movie");

        store.RemoveUser(userId);

        Assert.Null(store.GetMoviePlayed(userId, movieId));
        Assert.Null(store.GetSeriesObservation(userId, seriesId));
        Assert.Null(store.GetRemoved(userId, movieId));
    }

    [Fact]
    public void CorruptStateFile_RecoversFromLastKnownGoodBackup()
    {
        var userId = Guid.NewGuid();
        var firstMovie = Guid.NewGuid();
        var secondMovie = Guid.NewGuid();
        var dir = Path.Combine(_root, "watchlist");

        var first = CreateStore();
        first.EnsureOptions("A");
        first.SetMoviePlayed(userId, firstMovie, true);
        Assert.True(first.Save());
        first.SetMoviePlayed(userId, secondMovie, false);
        Assert.True(first.Save());

        // The .bak copy holds the state before the second movie was added.
        Assert.True(File.Exists(Path.Combine(dir, "state.json.bak")));
        File.WriteAllText(Path.Combine(dir, "state.json"), "{corrupt");

        var recovered = CreateStore();
        recovered.EnsureOptions("A");

        Assert.True(recovered.GetMoviePlayed(userId, firstMovie));
        Assert.Null(recovered.GetMoviePlayed(userId, secondMovie));
        Assert.NotEmpty(Directory.GetFiles(dir, "state.json.corrupt-*"));
    }

    [Fact]
    public void UppercaseGuidKeys_AreRekeyedOnLoad()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();

        Directory.CreateDirectory(Path.Combine(_root, "watchlist"));
        File.WriteAllText(
            Path.Combine(_root, "watchlist", "state.json"),
            $$"""
            {
              "SchemaVersion": 2,
              "OptionsSignature": "A",
              "Users": {
                "{{userId.ToString("N").ToUpperInvariant()}}": {
                  "Movies": {
                    "{{movieId.ToString("N").ToUpperInvariant()}}": { "Played": true }
                  }
                }
              }
            }
            """);

        var store = CreateStore();
        store.EnsureOptions("A");

        Assert.True(store.GetMoviePlayed(userId, movieId));
    }

    [Fact]
    public void ConcurrentSetGetSave_RemainsConsistent()
    {
        var store = CreateStore();
        store.EnsureOptions("A");
        var userId = Guid.NewGuid();
        var movieIds = Enumerable.Range(0, 64).Select(_ => Guid.NewGuid()).ToArray();

        Parallel.ForEach(movieIds, movieId =>
        {
            store.SetMoviePlayed(userId, movieId, true);
            Assert.True(store.GetMoviePlayed(userId, movieId));
            store.Save();
        });

        Assert.True(store.Save());
        foreach (var movieId in movieIds)
        {
            Assert.True(store.GetMoviePlayed(userId, movieId));
        }

        var reloaded = CreateStore();
        foreach (var movieId in movieIds)
        {
            Assert.True(reloaded.GetMoviePlayed(userId, movieId));
        }
    }

    [Fact]
    public void ConcurrentSaves_DoNotLoseNewerSnapshots()
    {
        var store = CreateStore();
        store.EnsureOptions("A");
        var userId = Guid.NewGuid();
        var movieIds = Enumerable.Range(0, 24).Select(_ => Guid.NewGuid()).ToArray();

        Parallel.ForEach(movieIds, movieId =>
        {
            store.SetMoviePlayed(userId, movieId, true);
            Assert.True(store.Save());
        });

        var reloaded = CreateStore();
        foreach (var movieId in movieIds)
        {
            Assert.True(reloaded.GetMoviePlayed(userId, movieId), $"movie {movieId} missing after concurrent saves");
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private WatchlistStateStore CreateStore()
    {
        return new WatchlistStateStore(_root, NullLogger<WatchlistStateStore>.Instance);
    }
}
