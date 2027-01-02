using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Watchlist.Configuration;
using Jellyfin.Plugin.Watchlist.Logic;
using Jellyfin.Plugin.Watchlist.Models;
using Jellyfin.Plugin.Watchlist.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Watchlist.Tests;

/// <summary>
/// Service-level safety tests for the audit fixes. Plugin.Instance and the
/// BaseItem statics are process-wide, so these tests run sequentially in a
/// dedicated collection and restore statics afterwards.
/// </summary>
[Collection("WatchlistSequential")]
public sealed class WatchlistServiceSafetyTests : IDisposable
{
    private ILibraryManager? _previousLibraryManager;
    private MediaBrowser.Model.IO.IFileSystem? _previousFileSystem;
    private bool _capturedStatics;
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "jellyfin-watchlist-service-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MissingPluginInstanceDuringScan_DoesNotRemoveOrRecordTombstone()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Mid-scan config loss" };
        var logger = new RecordingLogger<WatchlistService>();
        var saveCalls = 0;
        var userDataCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            item => new UserItemData { Key = "0", Played = true, IsFavorite = false },
            () => saveCalls++,
            logger,
            onGetUserData: () =>
            {
                userDataCalls++;
                ResetPluginInstance();
            });
        harness.Store.SetMoviePlayed(harness.User.Id, movieId, false);
        Assert.NotNull(Plugin.Instance);
        Assert.NotNull(Plugin.Instance.Configuration);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.True(userDataCalls > 0, "GetUserData was not called: " + string.Join(" | ", logger.Messages));
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, movieId));
        Assert.False(harness.Store.GetMoviePlayed(harness.User.Id, movieId), string.Join("\n", logger.Messages));
        Assert.Contains(logger.Messages, message => message.Contains("configuration is unavailable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FailedUnfavorite_DoesNotRecordTombstoneAndKeepsRetryBaseline()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Already unfavorited" };
        var logger = new RecordingLogger<WatchlistService>();
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            item => new UserItemData { Key = "0", Played = true, IsFavorite = false },
            () => saveCalls++,
            logger,
            favoriteLookupReturnsEmpty: true);
        harness.Store.SetMoviePlayed(harness.User.Id, movieId, false);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, movieId));
        Assert.False(harness.Store.GetMoviePlayed(harness.User.Id, movieId));
    }

    [Fact]
    public void AiringLookupFailure_FailsClosedAndLogsWarning()
    {
        var userId = Guid.NewGuid();
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Airing lookup failure",
            Status = SeriesStatus.Ended
        };
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series],
            item => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => { },
            logger,
            onItemsQuery: _ => throw new IOException("episode lookup failed"));

        var options = WatchlistOptions.From(new PluginConfiguration());

        var airing = harness.Service.GetSeriesAiring(harness.User, series, options);

        Assert.True(airing.IsAiring);
        Assert.True(airing.IsUnknown);
        Assert.Contains(logger.Messages, message => message.Contains("failed to check airing state", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ClearFolderPlayedState_UsesTargetedPartialUpdate()
    {
        var userId = Guid.NewGuid();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Rewatch reset" };
        UpdateUserItemDataDto? savedDto = null;
        var fullSnapshotSaved = false;
        var harness = CreateHarness(
            userId,
            [movie],
            item => new UserItemData
            {
                Key = "0",
                Played = true,
                PlayCount = 4,
                PlaybackPositionTicks = 123,
                IsFavorite = true,
                Rating = 8
            },
            () => { },
            onSaveUserData: (data, dto) =>
            {
                if (data is not null)
                {
                    fullSnapshotSaved = true;
                }

                savedDto = dto;
            });

        var cleared = harness.Service.ClearFolderPlayedState(harness.User, movie);

        Assert.True(cleared);

        Assert.False(fullSnapshotSaved);
        Assert.NotNull(savedDto);
        Assert.False(savedDto.Played);
        Assert.Equal(0, savedDto.PlayCount);
        Assert.Equal(0, savedDto.PlaybackPositionTicks);
        Assert.Null(savedDto.IsFavorite);
        Assert.Null(savedDto.Rating);
        Assert.Null(savedDto.LastPlayedDate);
    }

    [Fact]
    public async Task MoviePlayedTransition_RemovesFavoriteAndRecordsTombstone()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Played transition" };
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => saveCalls++);
        harness.Store.SetMoviePlayed(harness.User.Id, movieId, false);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(1, saveCalls);
        Assert.NotNull(harness.Store.GetRemoved(harness.User.Id, movieId));
        Assert.Null(harness.Store.GetMoviePlayed(harness.User.Id, movieId));
    }

    [Fact]
    public async Task MovieAlreadyPlayedWhenFavorited_IsKept()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Already played" };
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => saveCalls++);
        harness.Store.SetMoviePlayed(harness.User.Id, movieId, true);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, movieId));
        Assert.True(harness.Store.GetMoviePlayed(harness.User.Id, movieId));
    }

    [Fact]
    public async Task DryRun_FirstSightingBaselinesWithoutRemoving()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Dry run first sighting" };
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => saveCalls++,
            configureConfig: config => config.DryRun = true);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.True(harness.Store.GetMoviePlayed(harness.User.Id, movieId));
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, movieId));
    }

    [Fact]
    public async Task ThrowingSave_DoesNotRecordTombstoneAndKeepsBaseline()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Save throws" };
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => saveCalls++,
            throwOnSaveUserData: true);
        harness.Store.SetMoviePlayed(harness.User.Id, movieId, false);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(1, saveCalls);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, movieId));
        Assert.False(harness.Store.GetMoviePlayed(harness.User.Id, movieId));
    }

    [Fact]
    public async Task ManualUnfavoriteDuringEvaluation_DoesNotRecordTombstone()
    {
        // The scan evaluates the movie as a favorite, but by the time
        // Unfavorite re-reads user data (and the fresh library listing) the
        // user has already unfavorited it manually.
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Manual unfavorite" };
        var saveCalls = 0;
        var calls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            _ =>
            {
                calls++;
                return calls == 1
                    ? new UserItemData { Key = "0", Played = true, IsFavorite = true }
                    : new UserItemData { Key = "0", Played = true, IsFavorite = false };
            },
            () => saveCalls++,
            favoriteLookupReturnsEmpty: true);
        harness.Store.SetMoviePlayed(harness.User.Id, movieId, false);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, movieId));
        Assert.False(harness.Store.GetMoviePlayed(harness.User.Id, movieId));
    }

    [Fact]
    public async Task ExemptTaggedMovie_IsNotRemoved()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie
        {
            Id = movieId,
            Name = "Exempt",
            Tags = ["keep-favorite"]
        };
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => saveCalls++);
        harness.Store.SetMoviePlayed(harness.User.Id, movieId, false);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.Null(harness.Store.GetMoviePlayed(harness.User.Id, movieId));
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, movieId));
    }

    [Fact]
    public async Task PendingMovieReset_NullUserData_KeepsTombstonePending()
    {
        // A transient null user-data read must not be read as "not played":
        // dropping the tombstone and baselining false would make the next
        // scan remove the movie instead of resetting it.
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Pending reset" };
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            _ => null,
            () => saveCalls++);
        harness.Store.SetRemoved(harness.User.Id, movieId, "Movie", pendingReset: true);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        var tombstone = harness.Store.GetRemoved(harness.User.Id, movieId);
        Assert.NotNull(tombstone);
        Assert.True(tombstone.PendingReset);
        Assert.Null(harness.Store.GetMoviePlayed(harness.User.Id, movieId));
        Assert.Equal(0, saveCalls);
    }

    [Fact]
    public async Task SeriesEpisodeReadFailure_PreservesObservation()
    {
        // Series episode reads go through the library manager, so a failure
        // can be injected there: the scan must keep the preset baseline and
        // remove nothing (the season equivalent is covered at the policy
        // layer, since Season.GetEpisodes enumerates cached folder children
        // rather than querying the library).
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var series = new Series
        {
            Id = seriesId,
            Name = "Unreadable episodes",
            Status = SeriesStatus.Ended
        };
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [series],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => saveCalls++,
            onItemsQuery: query => query.IncludeItemTypes is { Length: > 0 }
                && query.IncludeItemTypes.Contains(BaseItemKind.Episode)
                ? throw new IOException("episode read failed")
                : null);
        harness.Store.EnsureOptions(WatchlistOptions.From(new PluginConfiguration()).Signature);
        harness.Store.SetSeriesObservation(
            harness.User.Id,
            seriesId,
            new SeriesObservation(false, 5, 2, "FP"));

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        var observed = harness.Store.GetSeriesObservation(harness.User.Id, seriesId);
        Assert.NotNull(observed);
        Assert.False(observed.Complete);
        Assert.Equal(5, observed.EpisodeCount);
        Assert.Equal("FP", observed.ContentFingerprint);
        Assert.Equal(0, saveCalls);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seriesId));
    }

    [Fact]
    public async Task Reconcile_TwoUsers_KeepsBaselinesIsolated()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Shared movie" };
        var secondUser = new User("second-user", "Default", "Default");
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => saveCalls++,
            secondUser: secondUser);

        // Only the first user has an unplayed baseline; the second user's
        // first sighting of the already-played movie must be kept.
        harness.Store.SetMoviePlayed(harness.User.Id, movieId, false);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(1, saveCalls);
        Assert.NotNull(harness.Store.GetRemoved(harness.User.Id, movieId));
        Assert.Null(harness.Store.GetRemoved(secondUser.Id, movieId));
        Assert.True(harness.Store.GetMoviePlayed(secondUser.Id, movieId));
    }

    [Fact]
    public async Task ForcedReconcile_WithReconciliationDisabled_StillRemoves()
    {
        // Queue-drop rescue path: a forced scan must process items even when
        // reconciliation is disabled (previously RefreshOptionsForScan
        // aborted it on the first item, making the rescue inert).
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Forced scan" };
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => saveCalls++,
            configureConfig: config => config.EnableReconciliation = false);
        harness.Store.SetMoviePlayed(harness.User.Id, movieId, false);

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, movieId));

        await harness.Service.ReconcileAsync(
            progress: null,
            CancellationToken.None,
            forceReconcile: true);

        Assert.Equal(1, saveCalls);
        Assert.NotNull(harness.Store.GetRemoved(harness.User.Id, movieId));
    }

    [Fact]
    public async Task SeriesReadd_PostEvaluationFailure_PreservesTombstone()
    {
        // The non-reset re-add branch must evaluate before dropping the
        // tombstone: when the post-check evaluation throws, both the
        // tombstone and the (absent) baseline must survive for a later retry.
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var playedEpisodeId = Guid.NewGuid();
        var unplayedEpisodeId = Guid.NewGuid();
        var series = new Series
        {
            Id = seriesId,
            Name = "Re-add evaluation failure",
            Status = SeriesStatus.Ended
        };
        Episode Episode(Guid id, string name) => new()
        {
            Id = id,
            Name = name,
            ParentId = seriesId,
            SeasonId = seasonId,
            SeriesId = seriesId,
            IndexNumber = 1,
            ParentIndexNumber = 1,
            PremiereDate = DateTime.UtcNow.AddDays(-1)
        };

        var episodeQueries = 0;
        var harness = CreateHarness(
            userId,
            [series],
            item => item is Episode episode
                ? new UserItemData { Key = "0", Played = episode.Id == playedEpisodeId, IsFavorite = false }
                : new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => { },
            onItemsQuery: query =>
            {
                if (query.IncludeItemTypes is { Length: > 0 }
                    && query.IncludeItemTypes.Contains(BaseItemKind.Episode)
                    && ++episodeQueries >= 3)
                {
                    throw new IOException("episode read failed on post-check");
                }

                return null;
            },
            libraryItems: [Episode(playedEpisodeId, "E1"), Episode(unplayedEpisodeId, "E2")]);
        harness.Store.SetRemoved(harness.User.Id, seriesId, "Series");

        var change = new UserDataChange(
            harness.User.Id,
            seriesId,
            WatchlistItemKind.Series,
            Guid.Empty,
            Guid.Empty,
            IsFavorite: true,
            Played: false,
            UserDataSaveReason.UpdateUserRating);
        await harness.Service.HandleUserDataChangesAsync([change], CancellationToken.None);

        Assert.NotNull(harness.Store.GetRemoved(harness.User.Id, seriesId));
        Assert.Null(harness.Store.GetSeriesObservation(harness.User.Id, seriesId));
    }

    [Fact]
    public async Task RewatchReset_FavoriteLookupFailure_KeepsResetPending()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Reset favorite lookup failure" };
        var logger = new RecordingLogger<WatchlistService>();
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [movie],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = false },
            () => saveCalls++,
            logger,
            onItemsQuery: query => query.ItemIds is { Length: > 0 }
                ? throw new IOException("favorite lookup failed")
                : null);
        harness.Store.SetRemoved(harness.User.Id, movieId, nameof(WatchlistItemKind.Movie));

        var change = new UserDataChange(
            harness.User.Id,
            movieId,
            WatchlistItemKind.Movie,
            Guid.Empty,
            Guid.Empty,
            IsFavorite: true,
            Played: true,
            UserDataSaveReason.TogglePlayed);
        await harness.Service.HandleUserDataChangesAsync([change], CancellationToken.None);

        var tombstone = harness.Store.GetRemoved(harness.User.Id, movieId);
        Assert.NotNull(tombstone);
        Assert.True(tombstone.PendingReset);
        Assert.Equal(0, saveCalls);
        Assert.Contains(logger.Messages, message => message.Contains("skipping rewatch reset", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SeriesRewatchReset_PreCheckException_KeepsResetPending()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var series = new Series
        {
            Id = seriesId,
            Name = "Reset pre-check failure",
            Status = SeriesStatus.Ended
        };
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => { },
            logger,
            onItemsQuery: query => query.IncludeItemTypes is { Length: > 0 }
                && query.IncludeItemTypes.Contains(BaseItemKind.Episode)
                ? throw new IOException("episode read failed")
                : null,
            configureConfig: config => config.WaitForAiring = false);
        harness.Store.SetRemoved(harness.User.Id, seriesId, nameof(WatchlistItemKind.Series));
        Assert.True(harness.Store.Save());

        var change = new UserDataChange(
            harness.User.Id,
            seriesId,
            WatchlistItemKind.Series,
            Guid.Empty,
            Guid.Empty,
            IsFavorite: true,
            Played: false,
            UserDataSaveReason.UpdateUserRating);
        await harness.Service.HandleUserDataChangesAsync([change], CancellationToken.None);

        var tombstone = harness.Store.GetRemoved(harness.User.Id, seriesId);
        Assert.NotNull(tombstone);
        Assert.True(tombstone.PendingReset);
        Assert.Null(harness.Store.GetSeriesObservation(harness.User.Id, seriesId));
        Assert.Contains(logger.Messages, message => message.Contains("keeping the reset pending", StringComparison.OrdinalIgnoreCase));

        var reloaded = new WatchlistStateStore(_root, NullLogger<WatchlistStateStore>.Instance);
        var persisted = reloaded.GetRemoved(harness.User.Id, seriesId);
        Assert.NotNull(persisted);
        Assert.True(persisted.PendingReset);
    }

    [Fact]
    public async Task SeriesPendingReset_ScanEvaluationFailure_PreservesTombstonePending()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var series = new Series
        {
            Id = seriesId,
            Name = "Pending reset scan failure",
            Status = SeriesStatus.Ended
        };
        var logger = new RecordingLogger<WatchlistService>();
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            [series],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => saveCalls++,
            logger,
            onItemsQuery: query => query.IncludeItemTypes is { Length: > 0 }
                && query.IncludeItemTypes.Contains(BaseItemKind.Episode)
                ? throw new IOException("episode read failed")
                : null,
            configureConfig: config => config.WaitForAiring = false);
        harness.Store.SetRemoved(harness.User.Id, seriesId, nameof(WatchlistItemKind.Series), pendingReset: true);
        Assert.True(harness.Store.Save());

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        var tombstone = harness.Store.GetRemoved(harness.User.Id, seriesId);
        Assert.NotNull(tombstone);
        Assert.True(tombstone.PendingReset);
        Assert.Null(harness.Store.GetSeriesObservation(harness.User.Id, seriesId));
        Assert.Equal(0, saveCalls);
        Assert.Contains(logger.Messages, message => message.Contains("failed to reconcile series", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EpisodeChange_PartialStateMutation_IsPersistedWhenSeriesEvaluationThrows()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var missingSeasonId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var series = new Series
        {
            Id = seriesId,
            Name = "Partial mutation series",
            Status = SeriesStatus.Ended
        };
        var episode = new Episode
        {
            Id = episodeId,
            Name = "Partial mutation episode",
            ParentId = seriesId,
            SeriesId = seriesId,
            SeasonId = missingSeasonId,
            ParentIndexNumber = 1,
            PremiereDate = DateTime.UtcNow.AddDays(-1)
        };
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series],
            _ => new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => { },
            logger,
            onItemsQuery: query => query.IncludeItemTypes is { Length: > 0 }
                && query.IncludeItemTypes.Contains(BaseItemKind.Episode)
                ? throw new IOException("episode read failed")
                : null,
            libraryItems: [episode]);
        harness.Store.SetSeasonObservation(
            harness.User.Id,
            missingSeasonId,
            new SeasonObservation(true, 1, 1, "FP"));
        Assert.True(harness.Store.Save());

        var change = new UserDataChange(
            harness.User.Id,
            episodeId,
            WatchlistItemKind.Episode,
            seriesId,
            missingSeasonId,
            IsFavorite: false,
            Played: true,
            UserDataSaveReason.TogglePlayed);
        await harness.Service.HandleUserDataChangesAsync([change], CancellationToken.None);

        Assert.Contains(logger.Messages, message => message.Contains("failed to process a user data change", StringComparison.OrdinalIgnoreCase));
        var reloaded = new WatchlistStateStore(_root, NullLogger<WatchlistStateStore>.Instance);
        Assert.Null(reloaded.GetSeasonObservation(harness.User.Id, missingSeasonId));
    }

    [Fact]
    public async Task SeriesFavorite_RemovesFavoritedSeasonsCleansStateAndNoTombstone()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var pendingSeasonId = Guid.NewGuid();
        var series = new Series
        {
            Id = seriesId,
            Name = "Series add",
            Status = SeriesStatus.Ended
        };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var pendingSeason = new Season
        {
            Id = pendingSeasonId,
            Name = "Season 2",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 2
        };
        var savedDtos = new List<UpdateUserItemDataDto>();
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season, pendingSeason],
            _ => new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            onSaveUserData: (_, dto) =>
            {
                if (dto is not null)
                {
                    savedDtos.Add(dto);
                }
            },
            onItemsQuery: AvoidEpisodeQueries);
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 2, 1, "FP1"));
        harness.Store.SetSeasonObservation(harness.User.Id, pendingSeasonId, new SeasonObservation(false, 2, 2, "FP2"));
        harness.Store.SetRemoved(harness.User.Id, pendingSeasonId, nameof(WatchlistItemKind.Season), pendingReset: true);

        var change = new UserDataChange(
            harness.User.Id,
            seriesId,
            WatchlistItemKind.Series,
            Guid.Empty,
            Guid.Empty,
            IsFavorite: true,
            Played: false,
            UserDataSaveReason.UpdateUserRating);
        await harness.Service.HandleUserDataChangesAsync([change], CancellationToken.None);

        Assert.Equal(2, saveCalls);
        Assert.Equal(2, savedDtos.Count);
        Assert.All(savedDtos, dto => Assert.False(dto.IsFavorite));
        Assert.Null(harness.Store.GetSeasonObservation(harness.User.Id, seasonId));
        Assert.Null(harness.Store.GetSeasonObservation(harness.User.Id, pendingSeasonId));
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seasonId));
        var pendingTombstone = harness.Store.GetRemoved(harness.User.Id, pendingSeasonId);
        Assert.NotNull(pendingTombstone);
        Assert.False(pendingTombstone.PendingReset);
        Assert.NotNull(harness.Store.GetSeriesObservation(harness.User.Id, seriesId));
        Assert.Contains(logger.Messages, message => message.Contains("removed Season 'Season 1'", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("because series 'Series add' was added", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SeriesFavorite_WhenRemoveSeasonsSettingDisabled_KeepsFavoritedSeasons()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Series disabled cleanup", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season],
            _ => new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            configureConfig: config => config.RemoveSeasonsWhenSeriesFavorited = false,
            onItemsQuery: AvoidEpisodeQueries);
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 2, 1, "FP"));

        var change = new UserDataChange(
            harness.User.Id,
            seriesId,
            WatchlistItemKind.Series,
            Guid.Empty,
            Guid.Empty,
            IsFavorite: true,
            Played: false,
            UserDataSaveReason.UpdateUserRating);
        await harness.Service.HandleUserDataChangesAsync([change], CancellationToken.None);

        Assert.Equal(0, saveCalls);
        var observed = harness.Store.GetSeasonObservation(harness.User.Id, seasonId);
        Assert.NotNull(observed);
        Assert.False(observed.Complete);
        Assert.Equal(1, observed.SeasonNumber);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seasonId));
        Assert.DoesNotContain(logger.Messages, message => message.Contains("because series", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SeriesFavorite_DryRun_LogsWouldRemoveSeasonAndKeepsObservations()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Dry run series", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season],
            _ => new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            configureConfig: config => config.DryRun = true,
            onItemsQuery: AvoidEpisodeQueries);
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 2, 1, "FP"));

        var change = new UserDataChange(
            harness.User.Id,
            seriesId,
            WatchlistItemKind.Series,
            Guid.Empty,
            Guid.Empty,
            IsFavorite: true,
            Played: false,
            UserDataSaveReason.UpdateUserRating);
        await harness.Service.HandleUserDataChangesAsync([change], CancellationToken.None);

        Assert.Equal(0, saveCalls);
        var observed = harness.Store.GetSeasonObservation(harness.User.Id, seasonId);
        Assert.NotNull(observed);
        Assert.False(observed.Complete);
        Assert.Equal(2, observed.EpisodeCount);
        Assert.Equal(1, observed.SeasonNumber);
        Assert.Equal("FP", observed.ContentFingerprint);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seasonId));
        Assert.Contains(
            logger.Messages,
            message => message.Contains(
                "Watchlist dry run: would remove Season 'Season 1' from favorites for user 'watchlist-test' because series 'Dry run series' was added.",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task SeriesFavorite_ExemptSeason_IsNotRemoved()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var exemptSeasonId = Guid.NewGuid();
        var normalSeasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Series with exempt season", Status = SeriesStatus.Ended };
        var exemptSeason = new Season
        {
            Id = exemptSeasonId,
            Name = "Exempt season",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1,
            Tags = ["keep-favorite"]
        };
        var normalSeason = new Season
        {
            Id = normalSeasonId,
            Name = "Normal season",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 2
        };
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, exemptSeason, normalSeason],
            _ => new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            onItemsQuery: AvoidEpisodeQueries);
        harness.Store.SetSeasonObservation(harness.User.Id, exemptSeasonId, new SeasonObservation(false, 2, 1, "EXEMPT"));
        harness.Store.SetSeasonObservation(harness.User.Id, normalSeasonId, new SeasonObservation(false, 2, 2, "NORMAL"));

        var change = new UserDataChange(
            harness.User.Id,
            seriesId,
            WatchlistItemKind.Series,
            Guid.Empty,
            Guid.Empty,
            IsFavorite: true,
            Played: false,
            UserDataSaveReason.UpdateUserRating);
        await harness.Service.HandleUserDataChangesAsync([change], CancellationToken.None);

        Assert.Equal(1, saveCalls);
        var exemptObserved = harness.Store.GetSeasonObservation(harness.User.Id, exemptSeasonId);
        Assert.NotNull(exemptObserved);
        Assert.Equal("EXEMPT", exemptObserved.ContentFingerprint);
        Assert.Null(harness.Store.GetSeasonObservation(harness.User.Id, normalSeasonId));
        Assert.DoesNotContain(
            logger.Messages,
            message => message.Contains("removed Season 'Exempt season'", StringComparison.Ordinal));
        Assert.Contains(
            logger.Messages,
            message => message.Contains("removed Season 'Normal season'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RatingObservedSeries_DoesNotRemoveSeasonFavoritedAfterward()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Observed series", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season],
            _ => new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            onItemsQuery: AvoidEpisodeQueries);
        harness.Store.EnsureOptions(WatchlistOptions.From(new PluginConfiguration()).Signature);
        harness.Store.SetSeriesObservation(harness.User.Id, seriesId, new SeriesObservation(false, 1, 1, "SERIES"));
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 2, 1, "SEASON"));

        var change = new UserDataChange(
            harness.User.Id,
            seriesId,
            WatchlistItemKind.Series,
            Guid.Empty,
            Guid.Empty,
            IsFavorite: true,
            Played: false,
            UserDataSaveReason.UpdateUserRating);
        await harness.Service.HandleUserDataChangesAsync([change], CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seasonId));
        var observed = harness.Store.GetSeasonObservation(harness.User.Id, seasonId);
        Assert.NotNull(observed);
        Assert.Equal("SEASON", observed.ContentFingerprint);
        Assert.DoesNotContain(logger.Messages, message => message.Contains("because series", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reconcile_FirstSightingSeries_RemovesFavoritedSeasons()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Offline series add", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var savedDtos = new List<UpdateUserItemDataDto>();
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season],
            _ => new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            onSaveUserData: (_, dto) =>
            {
                if (dto is not null)
                {
                    savedDtos.Add(dto);
                }
            },
            onItemsQuery: AvoidEpisodeQueries);
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 2, 1, "SEASON"));

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(1, saveCalls);
        Assert.Single(savedDtos);
        Assert.False(savedDtos[0].IsFavorite);
        Assert.Null(harness.Store.GetSeasonObservation(harness.User.Id, seasonId));
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seasonId));
        Assert.NotNull(harness.Store.GetSeriesObservation(harness.User.Id, seriesId));
        Assert.Contains(
            logger.Messages,
            message => message.Contains("because series 'Offline series add' was added", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reconcile_FirstSightingSeries_WithCompleteFavoritedSeason_RemovesSeasonWithoutTombstone()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Offline complete series add", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var episode = new Episode
        {
            Id = episodeId,
            Name = "Episode 1",
            ParentId = seasonId,
            SeasonId = seasonId,
            SeriesId = seriesId,
            IndexNumber = 1,
            ParentIndexNumber = 1,
            PremiereDate = DateTime.UtcNow.AddDays(-1)
        };
        var savedDtos = new List<UpdateUserItemDataDto>();
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season],
            item => item is Episode
                ? new UserItemData { Key = "0", Played = true, IsFavorite = false }
                : new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            onSaveUserData: (_, dto) =>
            {
                if (dto is not null)
                {
                    savedDtos.Add(dto);
                }
            },
            onItemsQuery: query => query.IncludeItemTypes is { Length: > 0 }
                && query.IncludeItemTypes.Contains(BaseItemKind.Episode)
                ? (IReadOnlyList<BaseItem>)[episode]
                : null);
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 1, 1, "OLD"));

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(1, saveCalls);
        Assert.Single(savedDtos);
        Assert.False(savedDtos[0].IsFavorite);
        Assert.Null(harness.Store.GetSeasonObservation(harness.User.Id, seasonId));
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seasonId));
        Assert.NotNull(harness.Store.GetSeriesObservation(harness.User.Id, seriesId));
        Assert.Contains(
            logger.Messages,
            message => message.Contains(
                "because series 'Offline complete series add' was added",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reconcile_DryRunFirstSightingSeriesWithCompleteSeason_LogsSeasonRemovalOnce()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Dry run offline series add", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var episode = new Episode
        {
            Id = episodeId,
            Name = "Episode 1",
            ParentId = seasonId,
            SeasonId = seasonId,
            SeriesId = seriesId,
            IndexNumber = 1,
            ParentIndexNumber = 1,
            PremiereDate = DateTime.UtcNow.AddDays(-1)
        };
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season],
            item => item is Episode
                ? new UserItemData { Key = "0", Played = true, IsFavorite = false }
                : new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            configureConfig: config => config.DryRun = true,
            onItemsQuery: query => query.IncludeItemTypes is { Length: > 0 }
                && query.IncludeItemTypes.Contains(BaseItemKind.Episode)
                ? (IReadOnlyList<BaseItem>)[episode]
                : null);
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 1, 1, "OLD"));

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        var observed = harness.Store.GetSeasonObservation(harness.User.Id, seasonId);
        Assert.NotNull(observed);
        Assert.Equal("OLD", observed.ContentFingerprint);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seasonId));
        Assert.Single(
            logger.Messages,
            message => message.Contains("would remove Season 'Season 1'", StringComparison.Ordinal));
        Assert.Contains(
            logger.Messages,
            message => message.Contains(
                "because series 'Dry run offline series add' was added",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reconcile_ObservedSeries_DoesNotRemoveFavoritedSeason()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Offline observed series", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season],
            _ => new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            onItemsQuery: AvoidEpisodeQueries);
        harness.Store.EnsureOptions(WatchlistOptions.From(new PluginConfiguration()).Signature);
        harness.Store.SetSeriesObservation(harness.User.Id, seriesId, new SeriesObservation(false, 1, 1, "SERIES"));
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 2, 1, "SEASON"));

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seasonId));
        Assert.NotNull(harness.Store.GetSeasonObservation(harness.User.Id, seasonId));
        Assert.Contains(
            logger.Messages,
            message => message.Contains("reconciliation finished", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains("because series", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SeriesFavorite_WithAutoRemoveSeriesDisabled_KeepsFavoritedSeasonsAcrossEvents()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Series disabled auto remove", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season],
            _ => new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            configureConfig: config =>
            {
                config.AutoRemoveSeries = false;
                config.RemoveSeasonsWhenSeriesFavorited = true;
            },
            onItemsQuery: AvoidEpisodeQueries);
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 2, 1, "SEASON"));

        var changes = new[]
        {
            new UserDataChange(
                harness.User.Id,
                seriesId,
                WatchlistItemKind.Series,
                Guid.Empty,
                Guid.Empty,
                IsFavorite: true,
                Played: false,
                UserDataSaveReason.UpdateUserRating),
            new UserDataChange(
                harness.User.Id,
                seriesId,
                WatchlistItemKind.Series,
                Guid.Empty,
                Guid.Empty,
                IsFavorite: true,
                Played: true,
                UserDataSaveReason.TogglePlayed)
        };
        await harness.Service.HandleUserDataChangesAsync(changes, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        var observed = harness.Store.GetSeasonObservation(harness.User.Id, seasonId);
        Assert.NotNull(observed);
        Assert.False(observed.Complete);
        Assert.Equal(2, observed.EpisodeCount);
        Assert.Equal(1, observed.SeasonNumber);
        Assert.Equal("SEASON", observed.ContentFingerprint);
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seasonId));
        Assert.Null(harness.Store.GetSeriesObservation(harness.User.Id, seriesId));
        Assert.DoesNotContain(
            logger.Messages,
            message => message.Contains("because series", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NonWatchlistMovieAndEpisodeEvents_DoNotCreateOrRewriteStateFile()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Not a favorite movie" };
        var series = new Series { Id = seriesId, Name = "Not a favorite series", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var episode = new Episode
        {
            Id = episodeId,
            Name = "Episode 1",
            ParentId = seasonId,
            SeasonId = seasonId,
            SeriesId = seriesId,
            IndexNumber = 1,
            ParentIndexNumber = 1,
            PremiereDate = DateTime.UtcNow.AddDays(-1)
        };
        var saveCalls = 0;
        var harness = CreateHarness(
            userId,
            favorites: [],
            getUserData: _ => new UserItemData { Key = "0", Played = true, IsFavorite = false },
            onSave: () => saveCalls++,
            favoriteLookupReturnsEmpty: true,
            libraryItems: [movie, series, season, episode]);

        // Load and align the state store first so the batch's options check
        // cannot be the source of a write; the events themselves must not
        // create or rewrite the file.
        harness.Store.EnsureOptions(WatchlistOptions.From(new PluginConfiguration()).Signature);
        var statePath = Path.Combine(_root, "watchlist", "state.json");
        Assert.True(File.Exists(statePath));
        File.Delete(statePath);

        var changes = new[]
        {
            new UserDataChange(
                harness.User.Id,
                movieId,
                WatchlistItemKind.Movie,
                Guid.Empty,
                Guid.Empty,
                IsFavorite: false,
                Played: true,
                UserDataSaveReason.TogglePlayed),
            new UserDataChange(
                harness.User.Id,
                episodeId,
                WatchlistItemKind.Episode,
                seriesId,
                seasonId,
                IsFavorite: false,
                Played: true,
                UserDataSaveReason.TogglePlayed)
        };

        await harness.Service.HandleUserDataChangesAsync(changes, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.False(File.Exists(statePath));

        // Existing state must not be rewritten either.
        Assert.True(harness.Store.Save());
        var oldWriteTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(statePath, oldWriteTime);

        await harness.Service.HandleUserDataChangesAsync(changes, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.Equal(oldWriteTime, File.GetLastWriteTimeUtc(statePath));
    }

    [Fact]
    public async Task Reconcile_OfflineSeriesReaddWithTombstone_RemovesFavoritedSeasonsBeforeReset()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Offline tombstone readd", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var savedDtos = new List<UpdateUserItemDataDto>();
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season],
            _ => new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            onSaveUserData: (_, dto) =>
            {
                if (dto is not null)
                {
                    savedDtos.Add(dto);
                }
            },
            onItemsQuery: AvoidEpisodeQueries);
        harness.Store.EnsureOptions(WatchlistOptions.From(new PluginConfiguration()).Signature);
        harness.Store.SetRemoved(harness.User.Id, seriesId, nameof(WatchlistItemKind.Series));
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 2, 1, "SEASON"));

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(1, saveCalls);
        var dto = Assert.Single(savedDtos);
        Assert.False(dto.IsFavorite);
        Assert.Null(harness.Store.GetSeasonObservation(harness.User.Id, seasonId));
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seasonId));
        Assert.Null(harness.Store.GetRemoved(harness.User.Id, seriesId));
        Assert.NotNull(harness.Store.GetSeriesObservation(harness.User.Id, seriesId));
        Assert.Equal(
            1,
            logger.Messages.Count(message => message.Contains(
                "because series 'Offline tombstone readd' was added",
                StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Reconcile_OfflineSeriesReaddWithTombstone_DryRun_LogsSeasonCleanupOnce()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Dry run tombstone readd", Status = SeriesStatus.Ended };
        var season = new Season
        {
            Id = seasonId,
            Name = "Season 1",
            SeriesId = seriesId,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [series, season],
            _ => new UserItemData { Key = "0", Played = false, IsFavorite = true },
            () => saveCalls++,
            logger,
            configureConfig: config => config.DryRun = true,
            onItemsQuery: AvoidEpisodeQueries);
        harness.Store.EnsureOptions(WatchlistOptions.From(new PluginConfiguration()).Signature);
        harness.Store.SetRemoved(harness.User.Id, seriesId, nameof(WatchlistItemKind.Series));
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 2, 1, "SEASON"));

        await harness.Service.ReconcileAsync(progress: null, CancellationToken.None);

        Assert.Equal(0, saveCalls);
        var observed = harness.Store.GetSeasonObservation(harness.User.Id, seasonId);
        Assert.NotNull(observed);
        Assert.Equal("SEASON", observed.ContentFingerprint);
        Assert.Equal(
            1,
            logger.Messages.Count(message => message.Contains(
                "would remove Season 'Season 1'",
                StringComparison.Ordinal)));
        Assert.Contains(
            logger.Messages,
            message => message.Contains(
                "because series 'Dry run tombstone readd' was added",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExemptParentSeries_ProtectsSeasonWithEmptySeriesId()
    {
        var userId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var exemptSeries = new Series
        {
            Id = seriesId,
            Name = "Exempt parent",
            Status = SeriesStatus.Ended,
            Tags = ["keep-favorite"]
        };
        var season = new Season
        {
            Id = seasonId,
            Name = "Malformed season",
            SeriesId = Guid.Empty,
            ParentId = seriesId,
            IndexNumber = 1
        };
        var episode = new Episode
        {
            Id = episodeId,
            Name = "Episode 1",
            ParentId = seasonId,
            SeasonId = seasonId,
            SeriesId = seriesId,
            IndexNumber = 1,
            ParentIndexNumber = 1,
            PremiereDate = DateTime.UtcNow.AddDays(-1)
        };
        var saveCalls = 0;
        var logger = new RecordingLogger<WatchlistService>();
        var harness = CreateHarness(
            userId,
            [season],
            item => item is Episode
                ? new UserItemData { Key = "0", Played = true, IsFavorite = false }
                : new UserItemData { Key = "0", Played = true, IsFavorite = true },
            () => saveCalls++,
            logger,
            onItemsQuery: query => query.IncludeItemTypes is { Length: > 0 }
                && query.IncludeItemTypes.Contains(BaseItemKind.Episode)
                ? (IReadOnlyList<BaseItem>)[episode]
                : null,
            libraryItems: [exemptSeries]);
        harness.Store.EnsureOptions(WatchlistOptions.From(new PluginConfiguration()).Signature);
        harness.Store.SetSeasonObservation(harness.User.Id, seasonId, new SeasonObservation(false, 1, 1, "OLD"));

        var change = new UserDataChange(
            harness.User.Id,
            seasonId,
            WatchlistItemKind.Season,
            Guid.Empty,
            Guid.Empty,
            IsFavorite: true,
            Played: true,
            UserDataSaveReason.TogglePlayed);
        await harness.Service.HandleUserDataChangesAsync([change], CancellationToken.None);

        Assert.Equal(0, saveCalls);
        Assert.DoesNotContain(
            logger.Messages,
            message => message.Contains("removed Season", StringComparison.Ordinal));
        Assert.Null(harness.Store.GetSeasonObservation(harness.User.Id, seasonId));
    }

    private static IReadOnlyList<BaseItem>? AvoidEpisodeQueries(InternalItemsQuery query)
    {
        return query.IncludeItemTypes is { Length: > 0 }
            && query.IncludeItemTypes.Contains(BaseItemKind.Episode)
            ? Array.Empty<BaseItem>()
            : null;
    }

    public void Dispose()
    {
        ResetPluginInstance();
        if (_capturedStatics)
        {
            BaseItem.LibraryManager = _previousLibraryManager!;
            BaseItem.FileSystem = _previousFileSystem!;
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private Harness CreateHarness(
        Guid userId,
        IReadOnlyList<BaseItem> favorites,
        Func<BaseItem, UserItemData?> getUserData,
        Action onSave,
        RecordingLogger<WatchlistService>? logger = null,
        Action? onGetUserData = null,
        bool favoriteLookupReturnsEmpty = false,
        Func<MediaBrowser.Controller.Entities.InternalItemsQuery, IReadOnlyList<BaseItem>?>? onItemsQuery = null,
        Func<IReadOnlyList<Guid>, Dictionary<Guid, UserItemData>>? onUserDataBatch = null,
        Action<UserItemData?, UpdateUserItemDataDto?>? onSaveUserData = null,
        bool throwOnSaveUserData = false,
        IReadOnlyList<BaseItem>? libraryItems = null,
        User? secondUser = null,
        Action<PluginConfiguration>? configureConfig = null)
    {
        ResetPluginInstance();

        var user = new User("watchlist-test", "Default", "Default");
        var config = new PluginConfiguration
        {
            CompletionMode = "EndedAndFullyWatched",
            AutoRemoveMovies = true,
            AutoRemoveSeries = true,
            AutoRemoveSeasons = true,
            WaitForAiring = true,
            EnableRewatch = true,
            EnableReconciliation = true
        };
        configureConfig?.Invoke(config);

        var pluginXml = Proxy<IXmlSerializer>.Create((_, _) => null);
        var pluginPaths = Proxy<IApplicationPaths>.Create((method, _) =>
            method.ReturnType == typeof(string)
                ? Path.Combine(_root, "plugin-config")
                : DefaultValue(method.ReturnType));
        var plugin = new Plugin(pluginPaths, pluginXml);
        SetPluginConfiguration(plugin, config);

        // Query-aware pool: scan queries return favorites, ItemIds queries
        // return only matching items, ParentId queries return children.
        // (The previous fake returned favorites for every query, so wrong
        // query construction in production code could never fail a test.)
        var favoriteIds = favorites.Select(item => item.Id).ToHashSet();
        var pool = favorites
            .Concat((libraryItems ?? []).Where(item => !favoriteIds.Contains(item.Id)))
            .ToList();

        var libraryManager = Proxy<ILibraryManager>.Create((method, args) =>
        {
            switch (method.Name)
            {
                case "GetItemList":
                    var query = (MediaBrowser.Controller.Entities.InternalItemsQuery)args![0]!;
                    var custom = onItemsQuery?.Invoke(query);
                    if (custom is not null)
                    {
                        return custom;
                    }

                    if (query.ParentId != Guid.Empty)
                    {
                        IEnumerable<BaseItem> byParent = pool
                            .Where(item => item.ParentId == query.ParentId);
                        if (query.IncludeItemTypes is { Length: > 0 })
                        {
                            byParent = byParent.Where(item => query.IncludeItemTypes.Contains(KindOf(item)));
                        }

                        return byParent.ToList();
                    }

                    if (query.ItemIds is { Length: > 0 })
                    {
                        if (favoriteLookupReturnsEmpty)
                        {
                            return (IReadOnlyList<BaseItem>)[];
                        }

                        return pool.Where(item => query.ItemIds.Contains(item.Id)).ToList();
                    }

                    return favorites;
                case "GetItemById":
                    var id = (Guid)args![0]!;
                    return pool.FirstOrDefault(item => item.Id == id);
                case "GetLibraryOptions":
                    return new MediaBrowser.Model.Configuration.LibraryOptions
                    {
                        PreferredMetadataLanguage = "en"
                    };
                case "GetCollectionFolders":
                    return new List<Folder>();
                default:
                    return DefaultValue(method.ReturnType);
            }
        });
        if (!_capturedStatics)
        {
            _previousLibraryManager = BaseItem.LibraryManager;
            _previousFileSystem = BaseItem.FileSystem;
            _capturedStatics = true;
        }

        BaseItem.LibraryManager = libraryManager;
        BaseItem.FileSystem = Proxy<MediaBrowser.Model.IO.IFileSystem>.Create((method, args) =>
            method.Name == "IsPathFile"
                ? true
                : DefaultValue(method.ReturnType));

        var userManager = Proxy<IUserManager>.Create((method, args) =>
        {
            switch (method.Name)
            {
                case "GetUsers":
                    return secondUser is null ? new[] { user } : new[] { user, secondUser };
                case "GetUserById":
                    var requestedId = (Guid)args![0]!;
                    return requestedId == user.Id ? user
                        : requestedId == secondUser?.Id ? secondUser
                        : null;
                default:
                    return DefaultValue(method.ReturnType);
            }
        });

        var userDataManager = Proxy<IUserDataManager>.Create((method, args) =>
        {
            switch (method.Name)
            {
                case "GetUserData":
                    onGetUserData?.Invoke();
                    return getUserData((BaseItem)args![1]!);
                case "GetUserDataBatch":
                    var batchItems = (IReadOnlyList<BaseItem>)args![0]!;
                    if (onUserDataBatch is not null)
                    {
                        return onUserDataBatch(batchItems.Select(item => item.Id).ToList());
                    }

                    // Delegate to the same per-item data as the singular path
                    // so batch and singular evaluations cannot diverge.
                    return batchItems.ToDictionary(
                        item => item.Id,
                        item => getUserData(item) ?? new UserItemData { Key = "0" });
                case "SaveUserData":
                    onSave();
                    if (throwOnSaveUserData)
                    {
                        throw new IOException("simulated save failure");
                    }
                    if (args![2] is UpdateUserItemDataDto dto)
                    {
                        onSaveUserData?.Invoke(null, dto);
                    }
                    else
                    {
                        onSaveUserData?.Invoke((UserItemData)args[2]!, null);
                    }

                    return null;
                default:
                    return DefaultValue(method.ReturnType);
            }
        });

        var store = new WatchlistStateStore(_root, NullLogger<WatchlistStateStore>.Instance);
        ILogger<WatchlistService> serviceLogger = logger is null
            ? NullLogger<WatchlistService>.Instance
            : logger;
        var service = new WatchlistService(
            libraryManager,
            userManager,
            userDataManager,
            store,
            serviceLogger);

        return new Harness(user, store, service, libraryManager);
    }

    private static void ResetPluginInstance()
    {
        var property = typeof(Plugin).GetProperty(
            "Instance",
            BindingFlags.Public | BindingFlags.Static);
        property?.GetSetMethod(nonPublic: true)?.Invoke(null, [null]);
    }

    private static void SetPluginConfiguration(Plugin plugin, PluginConfiguration? configuration)
    {
        var property = typeof(Plugin).GetProperty("Configuration", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(property);
        property.GetSetMethod(nonPublic: true)!.Invoke(plugin, [configuration]);
    }

    private static BaseItemKind KindOf(BaseItem item)
    {
        return item switch
        {
            Movie => BaseItemKind.Movie,
            Series => BaseItemKind.Series,
            Season => BaseItemKind.Season,
            Episode => BaseItemKind.Episode,
            Folder => BaseItemKind.Folder,
            _ => BaseItemKind.UserRootFolder
        };
    }

    private static object? DefaultValue(Type? type)
    {
        if (type is null || type == typeof(void))
        {
            return null;
        }

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    [CollectionDefinition("WatchlistSequential", DisableParallelization = true)]
    public sealed class WatchlistSequentialCollection;

    private sealed record Harness(
        User User,
        WatchlistStateStore Store,
        WatchlistService Service,
        ILibraryManager LibraryManager);

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(
                exception is null
                    ? formatter(state, exception)
                    : formatter(state, exception) + " | " + exception);
        }
    }

    private class Proxy<T> : DispatchProxy
        where T : class
    {
        private Func<MethodInfo, object?[]?, object?>? _handler;

        public static T Create(Func<MethodInfo, object?[]?, object?> handler)
        {
            var proxy = Create<T, Proxy<T>>();
            ((Proxy<T>)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return _handler!(targetMethod!, args);
        }
    }
}
