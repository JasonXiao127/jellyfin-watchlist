using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Watchlist.Configuration;
using Jellyfin.Plugin.Watchlist.Logic;
using Jellyfin.Plugin.Watchlist.Models;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Watchlist.Services;

/// <summary>
/// Implements the watchlist rules against Jellyfin Favorites.
/// </summary>
public sealed class WatchlistService : IDisposable
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly WatchlistStateStore _stateStore;
    private readonly ILogger<WatchlistService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _warnedInvalidModes = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="WatchlistService"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="userDataManager">The user data manager.</param>
    /// <param name="stateStore">The observation store.</param>
    /// <param name="logger">The logger.</param>
    public WatchlistService(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        WatchlistStateStore stateStore,
        ILogger<WatchlistService> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _stateStore = stateStore;
        _logger = logger;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Deliberately do not dispose _gate: a worker or scheduled task may
        // still be waiting on it, and disposing would surface as
        // ObjectDisposedException there. The semaphore holds no unmanaged
        // kernel handle unless WaitHandle is accessed, so skipping Dispose
        // is safe.
    }

    /// <summary>
    /// Scans every user's favorites and removes completed items.
    /// </summary>
    /// <param name="progress">Optional progress reporting.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="forceReconcile">When <see langword="true"/>, scan even if reconciliation is disabled. Used to recover events dropped from the bounded work queue under load; normal scans honor the setting.</param>
    /// <returns>A task representing the scan.</returns>
    public async Task ReconcileAsync(
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        bool forceReconcile = false)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var config = Plugin.Instance?.Configuration;
            if (config is null)
            {
                _logger.LogWarning("Watchlist: plugin configuration is unavailable; skipping reconciliation.");
                return;
            }

            var options = BuildOptions(config);
            _stateStore.EnsureOptions(options.Signature);

            var users = _userManager.GetUsers().ToList();
            var validUserIds = users.Select(user => user.Id).ToHashSet();

            if (!options.EnableReconciliation && !forceReconcile)
            {
                _logger.LogInformation("Watchlist: reconciliation is disabled by configuration; skipping scan. Re-enable it to run scans.");
                _stateStore.PruneUsers(validUserIds);
                return;
            }

            if (!options.AutoRemoveMovies && !options.AutoRemoveSeries && !options.AutoRemoveSeasons)
            {
                _logger.LogInformation("Watchlist: all automatic removal options are disabled; skipping reconciliation.");
                _stateStore.PruneUsers(validUserIds);
                return;
            }

            var removed = 0;
            var processed = 0;
            var completed = true;

            for (var index = 0; index < users.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var user = users[index];
                try
                {
                    removed += ReconcileUser(user, options, cancellationToken, forceReconcile, out var aborted, out var userProcessed);
                    processed += userProcessed;
                    if (aborted)
                    {
                        completed = false;
                        break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Watchlist: failed to reconcile favorites for user '{UserName}'.",
                        user.Username);
                }

                progress?.Report((index + 1) * 100.0 / users.Count);
            }

            _stateStore.PruneUsers(validUserIds);

            if (completed)
            {
                _logger.LogInformation(
                    "Watchlist: reconciliation finished. Users checked: {UserCount}; favorites processed: {ProcessedCount}; favorites removed: {RemovedCount}; elapsed: {ElapsedSeconds:0.0}s.",
                    users.Count,
                    processed,
                    removed,
                    stopwatch.Elapsed.TotalSeconds);

                progress?.Report(100);
            }
            else
            {
                // Aborted scans (configuration changed or reconciliation was
                // disabled mid-scan) must not report as a completed cleanup.
                _logger.LogWarning(
                    "Watchlist: reconciliation aborted before completion. Users checked: {UserCount}; favorites processed: {ProcessedCount}; favorites removed: {RemovedCount}; elapsed: {ElapsedSeconds:0.0}s.",
                    users.Count,
                    processed,
                    removed,
                    stopwatch.Elapsed.TotalSeconds);

                // Surface the abort so a manual/daily cleanup run shows as
                // failed instead of green-with-partial-progress.
                throw new InvalidOperationException("Watchlist: reconciliation aborted before completion.");
            }
        }
        finally
        {
            bool saved;
            try
            {
                saved = _stateStore.Save();
            }
            finally
            {
                // Always release the gate, even when Save throws (for example
                // OperationCanceledException from a cancelled load).
                _gate.Release();
            }

            if (!saved && !cancellationToken.IsCancellationRequested)
            {
                // Surface persistence failure to the caller (the scheduled
                // task reports a failed run) instead of claiming success.
                throw new InvalidOperationException("Watchlist: failed to persist state after reconciliation.");
            }
        }
    }

    /// <summary>
    /// Handles one copied user data event.
    /// </summary>
    /// <param name="change">The event data.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the event handling.</returns>
    public Task HandleUserDataChangeAsync(
        UserDataChange change,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);

        return HandleUserDataChangesAsync([change], cancellationToken);
    }

    /// <summary>
    /// Handles copied user data events, persisting state once for the batch.
    /// </summary>
    /// <param name="changes">The event data, in arrival order.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the event handling.</returns>
    public async Task HandleUserDataChangesAsync(
        IReadOnlyList<UserDataChange> changes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var dirty = false;
        try
        {
            var config = Plugin.Instance?.Configuration;
            if (config is null)
            {
                _logger.LogWarning("Watchlist: plugin configuration is unavailable; skipping user data change handling.");
                return;
            }

            var options = BuildOptions(config);
            try
            {
                _stateStore.EnsureOptions(options.Signature);
            }
            catch (Exception ex)
            {
                // A transient state-load failure must not abort the batch:
                // per-change handling retries the load on first use.
                _logger.LogWarning(ex, "Watchlist: failed to load state before handling user data changes; continuing, state will be retried per change.");
            }

            // Collapse episode events to the latest one per series+season:
            // handling an episode re-evaluates its series and its season, so
            // one pass per season covers the batch. Movie, series, and season
            // changes are never collapsed; the caller preserves the
            // favorite/rating change they need.
            var deduped = new List<UserDataChange>(changes.Count);
            var seenEpisodeScope = new HashSet<(Guid UserId, Guid SeriesId, Guid SeasonId)>();
            for (var index = changes.Count - 1; index >= 0; index--)
            {
                var candidate = changes[index];
                if (candidate is null)
                {
                    continue;
                }

                // Only collapse when the season is known: with an empty
                // SeasonId the key would merge episodes from different
                // seasons of the same series into the last one.
                if (candidate.Kind == WatchlistItemKind.Episode
                    && candidate.SeriesId != Guid.Empty
                    && candidate.SeasonId != Guid.Empty
                    && !seenEpisodeScope.Add((candidate.UserId, candidate.SeriesId, candidate.SeasonId)))
                {
                    continue;
                }

                deduped.Add(candidate);
            }

            deduped.Reverse();

            var users = new Dictionary<Guid, User?>();
            var expiryPrunedUsers = new HashSet<Guid>();

            foreach (var change in deduped)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (change is null)
                {
                    continue;
                }

                User? changeUser = null;
                try
                {
                    // Re-read the configuration per change so a toggle, test-mode
                    // flip, or completion-rule change mid-batch takes effect for
                    // the remaining changes, mirroring scans. A signature change
                    // also clears series baselines exactly like a scan restart.
                    var liveConfig = Plugin.Instance?.Configuration;
                    if (liveConfig is null)
                    {
                        _logger.LogWarning("Watchlist: plugin configuration became unavailable; skipping remaining user data changes.");
                        break;
                    }

                    var liveOptions = BuildOptions(liveConfig);
                    if (!string.Equals(liveOptions.Signature, options.Signature, StringComparison.Ordinal))
                    {
                        _stateStore.EnsureOptions(liveOptions.Signature);
                    }

                    options = liveOptions;

                    if (!users.TryGetValue(change.UserId, out var user))
                    {
                        user = _userManager.GetUserById(change.UserId);
                        users[change.UserId] = user;
                        if (user is null)
                        {
                            _stateStore.RemoveUser(change.UserId);
                            dirty = true;
                            continue;
                        }

                        // Tombstone expiry also runs on the event path, so it is
                        // honored even when reconciliation scans are disabled.
                        if (expiryPrunedUsers.Add(change.UserId)
                            && _stateStore.PruneExpiredTombstones(change.UserId, DateTime.UtcNow) > 0)
                        {
                            dirty = true;
                        }
                    }
                    else if (user is null)
                    {
                        continue;
                    }

                    changeUser = user;

                    try
                    {
                        if (HandleChange(user, change, options, cancellationToken))
                        {
                            dirty = true;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // HandleChange may have mutated state before throwing
                        // (for example a season removal before a later series
                        // evaluation failed). Persist that partial progress.
                        dirty = true;
                        _logger.LogError(
                            ex,
                            "Watchlist: failed to process a user data change for item {ItemId} and user '{UserName}'.",
                            change.ItemId,
                            changeUser?.Username ?? change.UserId.ToString());
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Resolution failures (user lookup, state load, expiry
                    // prune) skip only this change; the rest of the dequeued
                    // batch must not be lost with it. Save any partial state
                    // mutations defensively as well.
                    dirty = true;
                    _logger.LogError(
                        ex,
                        "Watchlist: failed to prepare a user data change for item {ItemId} and user '{UserName}'; skipping it.",
                        change.ItemId,
                        changeUser?.Username ?? change.UserId.ToString());
                }
            }

        }
        finally
        {
            try
            {
                // Save in finally so shutdown cancellation mid-batch does not
                // discard observations and tombstones mutated so far.
                if (dirty && !_stateStore.Save() && !_stateStore.Save())
                {
                    _logger.LogError("Watchlist: failed to persist state after handling user data changes; changes remain in memory only.");
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private int ReconcileUser(
        User user,
        WatchlistOptions options,
        CancellationToken cancellationToken,
        bool forceReconcile,
        out bool aborted,
        out int processedCount)
    {
        aborted = false;
        processedCount = 0;
        var favorites = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IsFavorite = true,
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season],
            Recursive = true
        });

        var allMovies = favorites.OfType<Movie>().ToList();
        var allSeries = favorites.OfType<Series>().ToList();
        var allSeasons = favorites.OfType<Season>().ToList();
        var removed = 0;

        foreach (var movie in allMovies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processedCount++;

            try
            {
                // Re-read the configuration for every item so enabling test
                // mode or disabling reconciliation mid-scan takes effect for
                // the remaining items instead of only for removals.
                if (!RefreshOptionsForScan(ref options, out aborted, forceReconcile))
                {
                    return removed;
                }

                // Retry a deferred rewatch reset before normal handling.
                // Offline re-adds (tombstone without pending flag) are not reset.
                if (TryResetPendingMovieInScan(user, movie, options))
                {
                    continue;
                }

                // Iterate every favorite even when movies are disabled: the
                // setting may be enabled again while this scan is running.
                if (!options.AutoRemoveMovies)
                {
                    continue;
                }

                if (IsExempt(movie, options))
                {
                    _stateStore.RemoveMovie(user.Id, movie.Id);
                    _stateStore.RemoveRemoved(user.Id, movie.Id);
                    continue;
                }

                var data = _userDataManager.GetUserData(user, movie);
                if (data is null)
                {
                    _logger.LogWarning(
                        "Watchlist: user data unavailable for movie '{MovieName}'; skipping without changing state.",
                        movie.Name);
                    continue;
                }

                var currentPlayed = data.Played;
                var observed = _stateStore.GetMoviePlayed(user.Id, movie.Id);

                if (RemovalPolicy.ShouldRemoveMovie(observed, currentPlayed))
                {
                    if (options.DryRun)
                    {
                        LogWouldRemove(user, movie);
                        continue;
                    }

                    if (!ConfirmRemovalStillWanted(user, movie, options))
                    {
                        continue;
                    }

                    if (!Unfavorite(user, movie))
                    {
                        // Keep the baseline so a later event or scan retries.
                        // A tombstone is only valid when the favorite was actually removed.
                        continue;
                    }

                    removed++;
                    _stateStore.RemoveMovie(user.Id, movie.Id);
                    _stateStore.SetRemoved(user.Id, movie.Id, nameof(WatchlistItemKind.Movie));
                }
                else if (observed is null || !options.DryRun)
                {
                    // Persist first sightings even in dry-run so a later scan
                    // can remove. Never persist a completion transition in dry-run.
                    _stateStore.SetMoviePlayed(user.Id, movie.Id, currentPlayed);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Watchlist: failed to reconcile movie '{MovieName}' for user '{UserName}'.",
                    movie.Name,
                    user.Username);
            }
        }

        var seriesCleanedSeasonIds = new HashSet<Guid>();

        foreach (var show in allSeries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processedCount++;

            try
            {
                if (!RefreshOptionsForScan(ref options, out aborted, forceReconcile))
                {
                    return removed;
                }

                // A tombstone means this series was auto-removed and has been
                // re-added while the plugin was offline. Clean up favorited
                // seasons before the pending-reset path consumes the tombstone,
                // matching the live HandleSeries event path.
                var seriesExempt = IsExempt(show, options);
                var seasonCleanupRan = false;
                if (_stateStore.GetRemoved(user.Id, show.Id) is not null
                    && !seriesExempt
                    && options.AutoRemoveSeries
                    && options.RemoveSeasonsWhenSeriesFavorited)
                {
                    removed += RemoveFavoritedSeasonsForSeries(user, show, options, seriesCleanedSeasonIds);
                    seasonCleanupRan = true;
                }

                if (TryResetPendingSeriesInScan(user, show, options))
                {
                    continue;
                }

                // As with movies, keep iterating so enabling series removal
                // mid-scan takes effect for the remaining items.
                if (!options.AutoRemoveSeries)
                {
                    continue;
                }

                if (seriesExempt)
                {
                    _stateStore.RemoveSeries(user.Id, show.Id);
                    _stateStore.RemoveRemoved(user.Id, show.Id);
                    continue;
                }

                var current = EvaluateSeries(user, show, options, out var snapshots);
                var observed = _stateStore.GetSeriesObservation(user.Id, show.Id);

                if (!seasonCleanupRan
                    && observed is null
                    && options.AutoRemoveSeries
                    && options.RemoveSeasonsWhenSeriesFavorited)
                {
                    removed += RemoveFavoritedSeasonsForSeries(user, show, options, seriesCleanedSeasonIds);
                }

                if (RemovalPolicy.ShouldRemoveSeries(observed, current))
                {
                    if (options.WaitForAiring)
                    {
                        var seriesAiring = GetSeriesAiringFromSnapshots(snapshots, options);
                        if (seriesAiring.IsAiring)
                        {
                            if (options.DryRun)
                            {
                                LogDryRunButAiring(user, show, seriesAiring);
                                continue;
                            }

                            LogAiringKept(user, show, seriesAiring);
                            _stateStore.SetSeriesObservation(
                                user.Id,
                                show.Id,
                                ToObservation(current));
                            continue;
                        }
                    }

                    if (options.DryRun)
                    {
                        LogWouldRemove(user, show);
                        continue;
                    }

                    if (!ConfirmRemovalStillWanted(user, show, options))
                    {
                        continue;
                    }

                    if (!Unfavorite(user, show))
                    {
                        // Keep the baseline so a later event or scan retries.
                        // A tombstone is only valid when the favorite was actually removed.
                        continue;
                    }

                    removed++;
                    _stateStore.RemoveSeries(user.Id, show.Id);
                    _stateStore.SetRemoved(user.Id, show.Id, nameof(WatchlistItemKind.Series));
                }
                else if (observed is null || (!options.DryRun && RemovalPolicy.ShouldReplaceSeriesObservation(observed, current)))
                {
                    _stateStore.SetSeriesObservation(
                        user.Id,
                        show.Id,
                        ToObservation(current));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Watchlist: failed to reconcile series '{SeriesName}' for user '{UserName}'.",
                    show.Name,
                    user.Username);
            }
        }

        foreach (var season in allSeasons)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processedCount++;

            try
            {
                if (!RefreshOptionsForScan(ref options, out aborted, forceReconcile))
                {
                    return removed;
                }

                // Series cleanup already removed (or, in dry-run, logged the
                // removal of) this season. Do not process it again: doing so
                // would resurrect a baseline, write a rewatch tombstone that
                // the series-cleanup path intentionally avoids, or duplicate
                // the dry-run log.
                if (seriesCleanedSeasonIds.Contains(season.Id))
                {
                    continue;
                }

                if (TryResetPendingSeasonInScan(user, season, options))
                {
                    continue;
                }

                if (!options.AutoRemoveSeasons)
                {
                    continue;
                }

                if (IsExempt(season, options))
                {
                    _stateStore.RemoveSeason(user.Id, season.Id);
                    _stateStore.RemoveRemoved(user.Id, season.Id);
                    continue;
                }

                var current = EvaluateSeason(user, season, options, out var snapshots);
                if (current.IsUnknown)
                {
                    // Failed episode read: preserve the baseline and any
                    // tombstone; the next scan retries with a working read.
                    continue;
                }

                var observed = _stateStore.GetSeasonObservation(user.Id, season.Id);

                if (RemovalPolicy.ShouldRemoveSeason(observed, current))
                {
                    if (options.WaitForAiring)
                    {
                        var seasonAiring = GetSeasonAiringFromSnapshots(snapshots, season, options);
                        if (seasonAiring.IsAiring)
                        {
                            if (options.DryRun)
                            {
                                LogDryRunButAiring(user, season, seasonAiring);
                                continue;
                            }

                            LogAiringKept(user, season, seasonAiring);
                            _stateStore.SetSeasonObservation(
                                user.Id,
                                season.Id,
                                ToSeasonObservation(current));
                            continue;
                        }
                    }

                    if (options.DryRun)
                    {
                        LogWouldRemove(user, season);
                        continue;
                    }

                    if (!ConfirmRemovalStillWanted(user, season, options))
                    {
                        continue;
                    }

                    if (!Unfavorite(user, season))
                    {
                        // Keep the baseline so a later event or scan retries.
                        // A tombstone is only valid when the favorite was actually removed.
                        continue;
                    }

                    removed++;
                    _stateStore.RemoveSeason(user.Id, season.Id);
                    _stateStore.SetRemoved(user.Id, season.Id, nameof(WatchlistItemKind.Season));
                }
                else if (observed is null || (!options.DryRun && RemovalPolicy.ShouldReplaceSeasonObservation(observed, current)))
                {
                    // First sightings persist even in dry-run; transitions do not.
                    _stateStore.SetSeasonObservation(
                        user.Id,
                        season.Id,
                        ToSeasonObservation(current));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Watchlist: failed to reconcile season '{SeasonName}' for user '{UserName}'.",
                    season.Name,
                    user.Username);
            }
        }

        _stateStore.PruneUser(
            user.Id,
            allMovies.Select(movie => movie.Id).ToHashSet(),
            allSeries.Select(show => show.Id).ToHashSet(),
            allSeasons.Select(season => season.Id).ToHashSet());

        PruneDeletedTombstones(user);

        var expiredTombstones = _stateStore.PruneExpiredTombstones(user.Id, DateTime.UtcNow);
        if (expiredTombstones > 0)
        {
            _logger.LogInformation(
                "Watchlist: pruned {TombstoneCount} expired removal tombstone(s) for user '{UserName}'.",
                expiredTombstones,
                user.Username);
        }

        return removed;
    }

    private bool HandleChange(
        User user,
        UserDataChange change,
        WatchlistOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var item = _libraryManager.GetItemById(change.ItemId);
        if (item is null)
        {
            return _stateStore.RemoveDeletedItem(user.Id, change.ItemId);
        }

        // An episode's own favorite flag is irrelevant. The watchlist entry is
        // the parent series or season, so episode play-state changes must still
        // be handled even when the episode itself was never favorited.
        if (item is Episode episode)
        {
            return HandleEpisode(user, episode, change, options, cancellationToken);
        }

        if (item is Season seasonItem)
        {
            return HandleSeasonEvent(user, seasonItem, change, options);
        }

        if (item is not (Movie or Series))
        {
            return false;
        }

        // Use the current favorite state plus the event snapshot, with a
        // fresh library query when they disagree or both say "not favorite".
        // Cached user data can stay stale after a library scan (single-item
        // lookups report IsFavorite=false while the list query and the
        // database report true); trusting the stale false would drop a valid
        // baseline and leave the favorite in place. Resolve it once here and
        // hand the result to the handler instead of querying again for movies.
        var data = _userDataManager.GetUserData(user, item);
        if (data is null)
        {
            return false;
        }

        if (!IsCurrentlyFavorite(user, item, data.IsFavorite, change.IsFavorite))
        {
            return _stateStore.RemoveItem(user.Id, item.Id);
        }

        return item switch
        {
            Movie movie => HandleMovie(user, movie, change, options, data),
            Series series => HandleSeries(user, series, change, options),
            _ => false
        };
    }

    private bool HandleMovie(
        User user,
        Movie movie,
        UserDataChange change,
        WatchlistOptions options,
        UserItemData data)
    {
        if (!options.AutoRemoveMovies || IsExempt(movie, options))
        {
            // A disabled type keeps its observations so re-enabling resumes
            // tracking; exempt items are still untracked while tagged.
            if (IsExempt(movie, options))
            {
                var removed = _stateStore.RemoveMovie(user.Id, movie.Id);
                // Dropping the tombstone: an exempt re-add must not reset later.
                removed |= _stateStore.RemoveRemoved(user.Id, movie.Id);
                return removed;
            }

            return false;
        }

        // Rewatch reset: a re-added movie the plugin removed restarts playback.
        if (TryResetMovieOnReadd(user, movie, options, data.Played))
        {
            return true;
        }

        // Favorite and rating updates share the same save reason, so a rating
        // change must never remove or advance tracking. Only a first sighting
        // or a changed play snapshot updates the baseline, using the event
        // snapshot: by the time a queued favorite event is handled the movie
        // may already be played, and re-reading the live state would lose the
        // favorite-while-unplayed transition.
        // Removals happen on playback, manual mark-played, and scans.
        if (change.SaveReason == UserDataSaveReason.UpdateUserRating)
        {
            var observedPlayed = _stateStore.GetMoviePlayed(user.Id, movie.Id);
            if (observedPlayed is null)
            {
                // First sighting persists even in dry-run so a later scan can remove.
                _stateStore.SetMoviePlayed(user.Id, movie.Id, change.Played);
                return true;
            }

            if (options.DryRun)
            {
                return false;
            }

            if (change.Played != observedPlayed.Value)
            {
                _stateStore.SetMoviePlayed(user.Id, movie.Id, change.Played);
                return true;
            }

            return false;
        }

        var currentPlayed = data.Played;
        var observed = _stateStore.GetMoviePlayed(user.Id, movie.Id);

        if (observed is null)
        {
            // First sighting persists even in dry-run.
            _stateStore.SetMoviePlayed(user.Id, movie.Id, currentPlayed);
            return true;
        }

        // A coalesced unplay whose replay already landed in the live data
        // still re-arms the baseline: the event snapshot is the only
        // evidence of it. Without this, unplay+replay in one batch would
        // leave observed=true and current=true, so the replay never removes.
        if (!change.Played && observed.Value)
        {
            if (options.DryRun)
            {
                return false;
            }

            _stateStore.SetMoviePlayed(user.Id, movie.Id, false);
            return true;
        }

        if (!currentPlayed)
        {
            if (options.DryRun)
            {
                return false;
            }

            if (observed.Value)
            {
                _stateStore.SetMoviePlayed(user.Id, movie.Id, false);
                return true;
            }

            return false;
        }

        if (!RemovalPolicy.ShouldRemoveMovie(observed, true))
        {
            return false;
        }

        if (options.DryRun)
        {
            LogWouldRemove(user, movie);
            return false;
        }

        if (!ConfirmRemovalStillWanted(user, movie, options))
        {
            return false;
        }

        if (!Unfavorite(user, movie))
        {
            // Keep the baseline so a later event or scan retries. Do not create
            // a removal tombstone for a favorite that was not actually removed.
            return false;
        }

        _stateStore.RemoveMovie(user.Id, movie.Id);
        _stateStore.SetRemoved(user.Id, movie.Id, nameof(WatchlistItemKind.Movie));
        return true;
    }

    private bool HandleSeries(
        User user,
        Series series,
        UserDataChange change,
        WatchlistOptions options)
    {
        var observed = _stateStore.GetSeriesObservation(user.Id, series.Id);
        var hasTombstone = _stateStore.GetRemoved(user.Id, series.Id) is not null;
        var seriesExempt = IsExempt(series, options);
        var dirty = false;
        if (!seriesExempt
            && options.AutoRemoveSeries
            && (observed is null || hasTombstone)
            && options.RemoveSeasonsWhenSeriesFavorited)
        {
            if (RemoveFavoritedSeasonsForSeries(user, series, options) > 0)
            {
                dirty = true;
            }
        }

        if (!options.AutoRemoveSeries || seriesExempt)
        {
            // A disabled type keeps its observations so re-enabling resumes
            // tracking; exempt items are still untracked while tagged.
            if (seriesExempt)
            {
                var removed = _stateStore.RemoveSeries(user.Id, series.Id);
                removed |= _stateStore.RemoveRemoved(user.Id, series.Id);
                return dirty || removed;
            }

            return dirty;
        }

        if (TryResetSeriesOnReadd(user, series, options))
        {
            return true;
        }

        // Favorite and rating updates share the same save reason. Baseline on
        // those events instead of removing: re-starring a completed series
        // must keep it, and a rating change must not remove it. Playback,
        // manual mark-played, and scans handle removals. An existing baseline
        // is only replaced when the new result qualifies, so rating a series
        // during a rewatch or a library outage cannot re-arm removal or shrink
        // the baseline that protects a kept series.
        if (change.SaveReason == UserDataSaveReason.UpdateUserRating)
        {
            var rated = EvaluateSeries(user, series, options);
            var previous = _stateStore.GetSeriesObservation(user.Id, series.Id);
            if (previous is null)
            {
                _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(rated));
                return true;
            }

            if (options.DryRun)
            {
                return dirty;
            }

            if (RemovalPolicy.ShouldReplaceSeriesObservation(previous, rated))
            {
                _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(rated));
                return true;
            }

            return dirty;
        }

        var current = EvaluateSeries(user, series, options, out var snapshots);
        observed = _stateStore.GetSeriesObservation(user.Id, series.Id);

        if (observed is null)
        {
            _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(current));
            return true;
        }

        if (!RemovalPolicy.ShouldRemoveSeries(observed, current))
        {
            if (options.DryRun || !RemovalPolicy.ShouldReplaceSeriesObservation(observed, current))
            {
                return dirty;
            }

            _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(current));
            return true;
        }

        if (options.WaitForAiring)
        {
            var airing = GetSeriesAiringFromSnapshots(snapshots, options);
            if (airing.IsAiring)
            {
                if (options.DryRun)
                {
                    LogDryRunButAiring(user, series, airing);
                    return dirty;
                }

                LogAiringKept(user, series, airing);
                _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(current));
                return true;
            }
        }

        if (options.DryRun)
        {
            LogWouldRemove(user, series);
            return dirty;
        }

        if (!ConfirmRemovalStillWanted(user, series, options))
        {
            return dirty;
        }

        if (!Unfavorite(user, series))
        {
            // Keep the baseline so a later event or scan retries. Do not create
            // a removal tombstone for a favorite that was not actually removed.
            return dirty;
        }

        _stateStore.RemoveSeries(user.Id, series.Id);
        _stateStore.SetRemoved(user.Id, series.Id, nameof(WatchlistItemKind.Series));
        return true;
    }

    private bool HandleSeasonEvent(
        User user,
        Season season,
        UserDataChange change,
        WatchlistOptions options)
    {
        var data = _userDataManager.GetUserData(user, season);
        if (data is null)
        {
            return false;
        }

        if (!IsCurrentlyFavorite(user, season, data.IsFavorite, change.IsFavorite))
        {
            return _stateStore.RemoveItem(user.Id, season.Id);
        }

        if (!options.AutoRemoveSeasons || IsExempt(season, options))
        {
            if (IsExempt(season, options))
            {
                var removed = _stateStore.RemoveSeason(user.Id, season.Id);
                removed |= _stateStore.RemoveRemoved(user.Id, season.Id);
                return removed;
            }

            return false;
        }

        if (TryResetSeasonOnReadd(user, season, options))
        {
            return true;
        }

        // Favorite/rating events only baseline; playback and scans remove.
        if (change.SaveReason == UserDataSaveReason.UpdateUserRating)
        {
            var rated = EvaluateSeason(user, season, options);
            if (rated.IsUnknown)
            {
                return false;
            }

            var previous = _stateStore.GetSeasonObservation(user.Id, season.Id);
            if (previous is null)
            {
                _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(rated));
                return true;
            }

            if (options.DryRun)
            {
                return false;
            }

            if (RemovalPolicy.ShouldReplaceSeasonObservation(previous, rated))
            {
                _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(rated));
                return true;
            }

            return false;
        }

        var current = EvaluateSeason(user, season, options, out var snapshots);
        if (current.IsUnknown)
        {
            return false;
        }

        var observed = _stateStore.GetSeasonObservation(user.Id, season.Id);

        if (observed is null)
        {
            _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(current));
            return true;
        }

        if (!RemovalPolicy.ShouldRemoveSeason(observed, current))
        {
            if (options.DryRun || !RemovalPolicy.ShouldReplaceSeasonObservation(observed, current))
            {
                return false;
            }

            _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(current));
            return true;
        }

        if (options.WaitForAiring)
        {
            var airing = GetSeasonAiringFromSnapshots(snapshots, season, options);
            if (airing.IsAiring)
            {
                if (options.DryRun)
                {
                    LogDryRunButAiring(user, season, airing);
                    return false;
                }

                LogAiringKept(user, season, airing);
                _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(current));
                return true;
            }
        }

        if (options.DryRun)
        {
            LogWouldRemove(user, season);
            return false;
        }

        if (!ConfirmRemovalStillWanted(user, season, options))
        {
            return false;
        }

        if (!Unfavorite(user, season))
        {
            // Keep the baseline so a later event or scan retries. Do not create
            // a removal tombstone for a favorite that was not actually removed.
            return false;
        }

        _stateStore.RemoveSeason(user.Id, season.Id);
        _stateStore.SetRemoved(user.Id, season.Id, nameof(WatchlistItemKind.Season));
        return true;
    }

    private bool HandleEpisode(
        User user,
        Episode episode,
        UserDataChange change,
        WatchlistOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var seriesId = change.SeriesId != Guid.Empty ? change.SeriesId : SafeFindSeriesId(episode);
        var seasonId = change.SeasonId != Guid.Empty ? change.SeasonId : SafeFindSeasonId(episode);

        var dirty = false;

        // Evaluate a favorited parent season first so a season completion is
        // not missed when the series itself is not favorited.
        if (seasonId != Guid.Empty)
        {
            var season = _libraryManager.GetItemById(seasonId) as Season;
            if (season is null)
            {
                var removed = _stateStore.RemoveSeason(user.Id, seasonId);
                removed |= _stateStore.RemoveDeletedItem(user.Id, seasonId);
                dirty |= removed;
            }
            else
            {
                var seasonData = _userDataManager.GetUserData(user, season);
                if (seasonData is not null && IsCurrentlyFavorite(user, season, seasonData.IsFavorite, eventIsFavorite: null))
                {
                    if (HandleSeasonFromEpisode(user, season, options))
                    {
                        dirty = true;
                    }
                }
                else if (seasonData is not null)
                {
                    // Not a favorite: drop stale observation but keep tombstones.
                    dirty |= _stateStore.RemoveSeason(user.Id, season.Id);
                }
            }
        }

        var series = seriesId == Guid.Empty
            ? null
            : _libraryManager.GetItemById(seriesId) as Series;

        if (series is null)
        {
            if (seriesId != Guid.Empty)
            {
                dirty |= _stateStore.RemoveSeries(user.Id, seriesId);
            }

            return dirty;
        }

        var seriesData = _userDataManager.GetUserData(user, series);
        if (seriesData is null)
        {
            return dirty;
        }

        // The episode's own favorite flag is irrelevant here; only the parent
        // series matters. Ignore the event snapshot and resolve the series
        // favorite with a fresh library query when the cached value says
        // "not favorite", since it can stay stale after a library scan.
        if (!IsCurrentlyFavorite(user, series, seriesData.IsFavorite, eventIsFavorite: null))
        {
            dirty |= _stateStore.RemoveSeries(user.Id, series.Id);
            return dirty;
        }

        if (!options.AutoRemoveSeries || IsExempt(series, options))
        {
            // A disabled type keeps its observations so re-enabling resumes
            // tracking; exempt items are still untracked while tagged.
            if (IsExempt(series, options))
            {
                var removed = _stateStore.RemoveSeries(user.Id, series.Id);
                removed |= _stateStore.RemoveRemoved(user.Id, series.Id);
                return dirty || removed;
            }

            return dirty;
        }

        // Episode events can be the first sign of a re-add when the series
        // favorite event was dropped: run the same reset check as direct
        // series events before baselining a still-complete series.
        if (TryResetSeriesOnReadd(user, series, options))
        {
            return true;
        }

        var current = EvaluateSeries(user, series, options, out var snapshots);
        var observed = _stateStore.GetSeriesObservation(user.Id, series.Id);

        if (observed is null)
        {
            _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(current));
            return true;
        }

        if (!RemovalPolicy.ShouldRemoveSeries(observed, current))
        {
            if (options.DryRun || !RemovalPolicy.ShouldReplaceSeriesObservation(observed, current))
            {
                return dirty;
            }

            _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(current));
            return true;
        }

        if (options.WaitForAiring)
        {
            var airing = GetSeriesAiringFromSnapshots(snapshots, options);
            if (airing.IsAiring)
            {
                if (options.DryRun)
                {
                    LogDryRunButAiring(user, series, airing);
                    return dirty;
                }

                LogAiringKept(user, series, airing);
                _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(current));
                return true;
            }
        }

        if (options.DryRun)
        {
            LogWouldRemove(user, series);
            return dirty;
        }

        if (!ConfirmRemovalStillWanted(user, series, options))
        {
            return dirty;
        }

        if (!Unfavorite(user, series))
        {
            // Keep the baseline so a later event or scan retries. Do not create
            // a removal tombstone for a favorite that was not actually removed.
            return dirty;
        }

        _stateStore.RemoveSeries(user.Id, series.Id);
        _stateStore.SetRemoved(user.Id, series.Id, nameof(WatchlistItemKind.Series));
        return true;
    }

    private bool HandleSeasonFromEpisode(User user, Season season, WatchlistOptions options)
    {
        if (!options.AutoRemoveSeasons || IsExempt(season, options))
        {
            if (IsExempt(season, options))
            {
                var removed = _stateStore.RemoveSeason(user.Id, season.Id);
                removed |= _stateStore.RemoveRemoved(user.Id, season.Id);
                return removed;
            }

            return false;
        }

        // Same re-add reset check as direct season events (see HandleEpisode).
        if (TryResetSeasonOnReadd(user, season, options))
        {
            return true;
        }

        var current = EvaluateSeason(user, season, options, out var snapshots);
        if (current.IsUnknown)
        {
            return false;
        }

        var observed = _stateStore.GetSeasonObservation(user.Id, season.Id);

        if (observed is null)
        {
            _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(current));
            return true;
        }

        if (!RemovalPolicy.ShouldRemoveSeason(observed, current))
        {
            if (options.DryRun || !RemovalPolicy.ShouldReplaceSeasonObservation(observed, current))
            {
                return false;
            }

            _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(current));
            return true;
        }

        if (options.WaitForAiring)
        {
            var airing = GetSeasonAiringFromSnapshots(snapshots, season, options);
            if (airing.IsAiring)
            {
                if (options.DryRun)
                {
                    LogDryRunButAiring(user, season, airing);
                    return false;
                }

                LogAiringKept(user, season, airing);
                _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(current));
                return true;
            }
        }

        if (options.DryRun)
        {
            LogWouldRemove(user, season);
            return false;
        }

        if (!ConfirmRemovalStillWanted(user, season, options))
        {
            return false;
        }

        if (!Unfavorite(user, season))
        {
            // Keep the baseline so a later event or scan retries. Do not create
            // a removal tombstone for a favorite that was not actually removed.
            return false;
        }

        _stateStore.RemoveSeason(user.Id, season.Id);
        _stateStore.SetRemoved(user.Id, season.Id, nameof(WatchlistItemKind.Season));
        return true;
    }

    private Guid SafeFindSeriesId(Episode episode)
    {
        try
        {
            return episode.FindSeriesId();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "Watchlist: could not resolve the series of episode '{EpisodeName}' ({EpisodeId}).",
                episode.Name,
                episode.Id);
            return Guid.Empty;
        }
    }

    private Guid SafeFindSeasonId(Episode episode)
    {
        try
        {
            return episode.FindSeasonId();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "Watchlist: could not resolve the season of episode '{EpisodeName}' ({EpisodeId}).",
                episode.Name,
                episode.Id);
            return Guid.Empty;
        }
    }

    internal CompletionResult EvaluateSeason(User user, Season season, WatchlistOptions options)
    {
        return EvaluateSeason(user, season, options, out _);
    }

    internal CompletionResult EvaluateSeason(
        User user,
        Season season,
        WatchlistOptions options,
        out IReadOnlyList<EpisodeSnapshot> snapshots)
    {
        // Fetch the superset including missing/virtual episodes once: the
        // completion evaluator filters them out, and the airing guard can
        // then reuse the same snapshots instead of a second enumeration.
        snapshots = [];
        var seasonNumber = season.IndexNumber ?? 1;
        List<Episode> episodes;
        try
        {
            episodes = season.GetEpisodes(user, new DtoOptions(false), shouldIncludeMissingEpisodes: true)
                .OfType<Episode>()
                .ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Fail closed: an unreadable season is unknown, not incomplete.
            // A synthetic 0-episode result would overwrite a real baseline
            // (or delete a rewatch tombstone) and let the next scan remove
            // the season without any viewing transition.
            _logger.LogWarning(
                ex,
                "Watchlist: failed to read episodes for season '{SeasonName}'; preserving existing tracking.",
                season.Name);
            return CompletionResult.Unknown(seasonNumber);
        }

        var present = episodes
            .Where(e => !e.IsMissingEpisode && !e.IsVirtualItem)
            .Cast<BaseItem>()
            .ToList();
        var userData = present.Count == 0
            ? new Dictionary<Guid, UserItemData>()
            : _userDataManager.GetUserDataBatch(present, user);

        var snapshotList = new List<EpisodeSnapshot>(episodes.Count);
        foreach (var episode in episodes)
        {
            var isMissing = episode.IsMissingEpisode || episode.IsVirtualItem;
            userData.TryGetValue(episode.Id, out var data);
            snapshotList.Add(new EpisodeSnapshot(
                episode.ParentIndexNumber,
                episode.PremiereDate,
                isMissing,
                data?.Played == true,
                episode.Id));
        }

        snapshots = snapshotList;
        return CompletionEvaluator.EvaluateSeason(snapshotList, seasonNumber, options, DateTime.UtcNow);
    }

    private CompletionResult EvaluateSeriesFullyWatched(User user, Series series, WatchlistOptions options)
    {
        // Literal fully-watched ignores the configured mode and status.
        var resetOptions = options with { Mode = CompletionMode.CaughtUp };
        return EvaluateSeries(user, series, resetOptions);
    }

    /// <summary>
    /// Builds airing snapshots from episodes. Played state is irrelevant for
    /// the airing guard, so no user data is fetched.
    /// </summary>
    private static List<EpisodeSnapshot> BuildAiringSnapshots(IEnumerable<Episode> episodes)
    {
        var snapshots = new List<EpisodeSnapshot>();
        foreach (var episode in episodes)
        {
            snapshots.Add(new EpisodeSnapshot(
                episode.ParentIndexNumber,
                episode.PremiereDate,
                episode.IsMissingEpisode || episode.IsVirtualItem,
                false,
                episode.Id));
        }

        return snapshots;
    }

    /// <summary>
    /// Checks whether a series is still airing in the scope of the configured
    /// mode. Missing and virtual episodes are included so announced future
    /// content stays visible; completion filtering is unchanged.
    /// </summary>
    private static AiringInfo GetSeriesAiringFromSnapshots(
        IReadOnlyList<EpisodeSnapshot> snapshots,
        WatchlistOptions options)
    {
        return AiringGuard.CheckSeriesAiring(snapshots, options, DateTime.UtcNow);
    }

    private static AiringInfo GetSeasonAiringFromSnapshots(
        IReadOnlyList<EpisodeSnapshot> snapshots,
        Season season,
        WatchlistOptions options)
    {
        return AiringGuard.CheckSeasonAiring(
            snapshots,
            season.IndexNumber ?? 1,
            options,
            DateTime.UtcNow);
    }

    internal AiringInfo GetSeriesAiring(User user, Series series, WatchlistOptions options)
    {
        if (options.Mode == CompletionMode.CaughtUp)
        {
            return AiringInfo.NotAiring;
        }

        return AiringGuard.CheckOrUnknown(
            () =>
            {
                var episodes = series
                    .GetEpisodes(user, new DtoOptions(false), shouldIncludeMissingEpisodes: true)
                    .OfType<Episode>()
                    .ToList();
                return AiringGuard.CheckSeriesAiring(BuildAiringSnapshots(episodes), options, DateTime.UtcNow);
            },
            ex => _logger.LogWarning(
                ex,
                "Watchlist: failed to check airing state for series '{SeriesName}'; keeping it because it may still be airing.",
                series.Name));
    }

    /// <summary>
    /// Checks whether any future episode exists anywhere in the series,
    /// regardless of completion mode. Used to gate rewatch resets.
    /// </summary>
    private AiringInfo GetSeriesFutureAiring(User user, Series series, WatchlistOptions options)
    {
        var resetOptions = options with { Mode = CompletionMode.EndedAndFullyWatched };
        return AiringGuard.CheckOrUnknown(
            () =>
            {
                var episodes = series
                    .GetEpisodes(user, new DtoOptions(false), shouldIncludeMissingEpisodes: true)
                    .OfType<Episode>()
                    .ToList();
                return AiringGuard.CheckSeriesAiring(BuildAiringSnapshots(episodes), resetOptions, DateTime.UtcNow);
            },
            ex => _logger.LogWarning(
                ex,
                "Watchlist: failed to check future episodes for series '{SeriesName}'; keeping progress to avoid resetting a show that may still air.",
                series.Name));
    }

    /// <summary>
    /// Checks whether a favorited season is still airing.
    /// </summary>
    private AiringInfo GetSeasonAiring(User user, Season season, WatchlistOptions options)
    {
        return AiringGuard.CheckOrUnknown(
            () =>
            {
                var episodes = season
                    .GetEpisodes(user, new DtoOptions(false), shouldIncludeMissingEpisodes: true)
                    .OfType<Episode>()
                    .ToList();
                return AiringGuard.CheckSeasonAiring(
                    BuildAiringSnapshots(episodes),
                    season.IndexNumber ?? 1,
                    options,
                    DateTime.UtcNow);
            },
            ex => _logger.LogWarning(
                ex,
                "Watchlist: failed to check airing state for season '{SeasonName}'; keeping it because it may still be airing.",
                season.Name));
    }


    /// <summary>
    /// Decides whether re-adding a series must never trigger a rewatch reset:
    /// the show has known future episodes, or its status says it is still
    /// active even when no future date is known (for example between seasons).
    /// </summary>
    private bool IsSeriesResetBlocked(User user, Series series, WatchlistOptions options, out bool isUnknown)
    {
        isUnknown = false;
        if (AiringGuard.IsSeriesActiveForReset(series.Status))
        {
            return true;
        }

        var airing = GetSeriesFutureAiring(user, series, options);
        isUnknown = airing.IsUnknown;
        return airing.IsAiring;
    }

    private void LogAiringKept(User user, BaseItem item, AiringInfo airing)
    {
        if (airing.IsUnknown)
        {
            _logger.LogWarning(
                "Watchlist: could not verify the airing state of '{ItemName}' for user '{UserName}'; keeping it in Favorites.",
                item.Name,
                user.Username);
            return;
        }

        if (airing.NextPremiere.HasValue)
        {
            _logger.LogInformation(
                "Watchlist: '{ItemName}' for user '{UserName}' is complete but still airing (next episode {NextPremiere:yyyy-MM-dd}); keeping it in Favorites.",
                item.Name,
                user.Username,
                airing.NextPremiere.Value);
        }
        else
        {
            _logger.LogInformation(
                "Watchlist: '{ItemName}' for user '{UserName}' is complete but still airing; keeping it in Favorites.",
                item.Name,
                user.Username);
        }
    }

    private void LogDryRunButAiring(User user, BaseItem item, AiringInfo airing)
    {
        if (airing.IsUnknown)
        {
            _logger.LogWarning(
                "Watchlist dry run: could not verify whether {ItemType} '{ItemName}' for user '{UserName}' is still airing; not counting it as removable.",
                item.GetType().Name,
                item.Name,
                user.Username);
            return;
        }

        if (airing.NextPremiere.HasValue)
        {
            _logger.LogInformation(
                "Watchlist dry run: would remove {ItemType} '{ItemName}' for user '{UserName}' but it is still airing (next episode {NextPremiere:yyyy-MM-dd}).",
                item.GetType().Name,
                item.Name,
                user.Username,
                airing.NextPremiere.Value);
        }
        else
        {
            _logger.LogInformation(
                "Watchlist dry run: would remove {ItemType} '{ItemName}' for user '{UserName}' but it is still airing.",
                item.GetType().Name,
                item.Name,
                user.Username);
        }
    }


    private CompletionResult EvaluateSeries(User user, Series series, WatchlistOptions options)
    {
        return EvaluateSeries(user, series, options, out _);
    }

    private CompletionResult EvaluateSeries(
        User user,
        Series series,
        WatchlistOptions options,
        out IReadOnlyList<EpisodeSnapshot> snapshots)
    {
        // Fetch the superset including missing and virtual episodes once:
        // latest-season mode needs announced future seasons to stay visible
        // to the newest-season guard, other modes filter missing episodes
        // out in the evaluator, and the airing guard reuses the same
        // snapshots instead of enumerating the series a second time.
        var episodes = series
            .GetEpisodes(user, new DtoOptions(false), shouldIncludeMissingEpisodes: true)
            .OfType<Episode>()
            .ToList();

        // Missing episodes have no meaningful user data to fetch.
        var presentEpisodes = episodes
            .Where(episode => !episode.IsMissingEpisode && !episode.IsVirtualItem)
            .Cast<BaseItem>()
            .ToList();
        var userData = presentEpisodes.Count == 0
            ? new Dictionary<Guid, UserItemData>()
            : _userDataManager.GetUserDataBatch(presentEpisodes, user);

        var snapshotList = new List<EpisodeSnapshot>(episodes.Count);
        foreach (var episode in episodes)
        {
            var isMissing = episode.IsMissingEpisode || episode.IsVirtualItem;
            userData.TryGetValue(episode.Id, out var episodeData);
            snapshotList.Add(new EpisodeSnapshot(
                episode.ParentIndexNumber,
                episode.PremiereDate,
                isMissing,
                episodeData?.Played == true,
                episode.Id));
        }

        var isEnded = SeriesStatusEvaluator.IsEnded(
            series.Status,
            options.TreatUnknownSeriesStatusAsEnded);

        snapshots = snapshotList;
        return CompletionEvaluator.Evaluate(
            new SeriesSnapshot(isEnded, snapshotList),
            options,
            DateTime.UtcNow);
    }

    /// <summary>
    /// Re-reads the current configuration before a removal and skips when a
    /// safety setting changed mid-scan. A long scan must not keep removing
    /// under stale options. Signature changes abort the scan separately.
    /// </summary>
    private bool ConfirmRemovalStillWanted(User user, BaseItem item, WatchlistOptions options)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            _logger.LogWarning(
                "Watchlist: plugin configuration is unavailable; skipping removal of '{ItemName}' for user '{UserName}'.",
                item.Name,
                user.Username);
            return false;
        }

        var fresh = BuildOptions(config);
        if (!string.Equals(fresh.Signature, options.Signature, StringComparison.Ordinal)
            || fresh.DryRun != options.DryRun
            || fresh.AutoRemoveMovies != options.AutoRemoveMovies
            || fresh.AutoRemoveSeries != options.AutoRemoveSeries
            || fresh.AutoRemoveSeasons != options.AutoRemoveSeasons
            || fresh.RemoveSeasonsWhenSeriesFavorited != options.RemoveSeasonsWhenSeriesFavorited
            || fresh.EnableRewatch != options.EnableRewatch
            || fresh.WaitForAiring != options.WaitForAiring
            || !string.Equals(fresh.ExemptTag, options.ExemptTag, StringComparison.OrdinalIgnoreCase)
            || IsExempt(item, fresh))
        {
            _logger.LogInformation(
                "Watchlist: configuration changed during scan, or the item is now exempt; skipping removal of '{ItemName}' for user '{UserName}'.",
                item.Name,
                user.Username);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Re-reads the current configuration during a scan. Returns false when the
    /// scan must stop: completion rules changed (state was cleared) or
    /// reconciliation was disabled mid-scan. Otherwise refreshes the snapshot
    /// so test-mode and toggle changes take effect for the remaining items.
    /// </summary>
    private bool RefreshOptionsForScan(ref WatchlistOptions options, out bool aborted, bool forceReconcile = false)
    {
        aborted = false;

        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            _logger.LogWarning("Watchlist: plugin configuration became unavailable during scan; stopping scan without further changes.");
            aborted = true;
            return false;
        }

        var fresh = BuildOptions(config);
        if (!string.Equals(fresh.Signature, options.Signature, StringComparison.Ordinal))
        {
            _logger.LogInformation("Watchlist: completion options changed during scan; stopping scan.");
            _stateStore.EnsureOptions(fresh.Signature);
            aborted = true;
            return false;
        }

        // A forced scan (queue-drop rescue) started precisely because
        // reconciliation may be disabled; only a non-forced scan stops here.
        if (!fresh.EnableReconciliation && !forceReconcile)
        {
            _logger.LogInformation("Watchlist: reconciliation was disabled during scan; stopping scan.");
            aborted = true;
            return false;
        }

        options = fresh;
        return true;
    }

    /// <summary>
    /// Re-reads the current configuration immediately before a rewatch reset
    /// clears played state. Resets are destructive and can run long after
    /// their evaluation started, so they need the same freshness check as
    /// removals: no rule change, test mode off, rewatch still enabled, and
    /// the item not newly exempt.
    /// </summary>
    private bool ConfirmResetStillWanted(User user, BaseItem item, WatchlistOptions options)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            _logger.LogWarning(
                "Watchlist: plugin configuration is unavailable; skipping rewatch reset of '{ItemName}' for user '{UserName}'.",
                item.Name,
                user.Username);
            return false;
        }

        var fresh = BuildOptions(config);
        if (!string.Equals(fresh.Signature, options.Signature, StringComparison.Ordinal)
            || fresh.DryRun
            || fresh.DryRun != options.DryRun
            || !fresh.EnableRewatch
            || fresh.EnableRewatch != options.EnableRewatch
            || fresh.AutoRemoveMovies != options.AutoRemoveMovies
            || fresh.AutoRemoveSeries != options.AutoRemoveSeries
            || fresh.AutoRemoveSeasons != options.AutoRemoveSeasons
            || fresh.WaitForAiring != options.WaitForAiring
            || IsExempt(item, fresh))
        {
            _logger.LogInformation(
                "Watchlist: configuration changed before a rewatch reset, test mode is on, or the item is now exempt; skipping reset of '{ItemName}' for user '{UserName}'.",
                item.Name,
                user.Username);
            return false;
        }

        // The evaluation may have run long: never clear played state on an
        // item the user has since unfavorited. Unlike removal checks, a
        // failed favorite lookup must fail closed here too: resetting is
        // destructive, so unconfirmed favorite state is not enough.
        var data = _userDataManager.GetUserData(user, item);
        if (data is null)
        {
            _logger.LogWarning(
                "Watchlist: user data unavailable for '{ItemName}' for user '{UserName}'; skipping rewatch reset.",
                item.Name,
                user.Username);
            return false;
        }

        if (!data.IsFavorite && IsFavoriteInLibrary(user, item.Id) != true)
        {
            _logger.LogInformation(
                "Watchlist: '{ItemName}' for user '{UserName}' is no longer a favorite (or its favorite status could not be confirmed); skipping rewatch reset.",
                item.Name,
                user.Username);
            return false;
        }

        return true;
    }

    private WatchlistOptions BuildOptions(PluginConfiguration config)
    {
        return WatchlistOptions.From(
            config,
            message =>
            {
                // Warn once per distinct invalid value: BuildOptions runs per
                // item in scans, and a bad stored mode would otherwise flood
                // the log with identical warnings for every favorite.
                lock (_warnedInvalidModes)
                {
                    if (_warnedInvalidModes.Add(message))
                    {
                        _logger.LogWarning("{WatchlistWarning}", message);
                    }
                }
            });
    }

    private int RemoveFavoritedSeasonsForSeries(
        User user,
        Series series,
        WatchlistOptions options,
        ISet<Guid>? cleanedSeasonIds = null)
    {
        if (!options.RemoveSeasonsWhenSeriesFavorited)
        {
            return 0;
        }

        List<Season> seasons;
        try
        {
            seasons = _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                IsFavorite = true,
                IncludeItemTypes = [BaseItemKind.Season],
                AncestorIds = [series.Id],
                Recursive = true
            }).OfType<Season>().ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Watchlist: failed to read favorited seasons for series '{SeriesName}' for user '{UserName}'; skipping season cleanup.",
                series.Name,
                user.Username);
            return 0;
        }

        var removed = 0;
        foreach (var season in seasons)
        {
            try
            {
                var belongsToSeries = season.SeriesId == series.Id
                    || (season.SeriesId == Guid.Empty && season.ParentId == series.Id);
                if (!belongsToSeries || IsExempt(season, options))
                {
                    continue;
                }

                var data = _userDataManager.GetUserData(user, season);
                if (data is null || !IsCurrentlyFavorite(user, season, data.IsFavorite, eventIsFavorite: null))
                {
                    continue;
                }

                if (options.DryRun)
                {
                    _logger.LogInformation(
                        "Watchlist dry run: would remove Season '{SeasonName}' from favorites for user '{UserName}' because series '{SeriesName}' was added.",
                        season.Name,
                        user.Username,
                        series.Name);
                    cleanedSeasonIds?.Add(season.Id);
                    continue;
                }

                if (!ConfirmRemovalStillWanted(user, season, options))
                {
                    continue;
                }

                if (!Unfavorite(user, season))
                {
                    continue;
                }

                _stateStore.RemoveSeason(user.Id, season.Id);
                var tombstone = _stateStore.GetRemoved(user.Id, season.Id);
                if (tombstone is not null && tombstone.PendingReset)
                {
                    _stateStore.SetRemovedPending(user.Id, season.Id, false);
                }

                cleanedSeasonIds?.Add(season.Id);
                removed++;
                _logger.LogInformation(
                    "Watchlist: removed Season '{SeasonName}' from favorites for user '{UserName}' because series '{SeriesName}' was added.",
                    season.Name,
                    user.Username,
                    series.Name);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Watchlist: failed to remove favorited season '{SeasonName}' of series '{SeriesName}' for user '{UserName}'.",
                    season.Name,
                    series.Name,
                    user.Username);
            }
        }

        return removed;
    }

    private bool Unfavorite(User user, BaseItem item)
    {
        var data = _userDataManager.GetUserData(user, item);
        if (data is null)
        {
            _logger.LogWarning(
                "Watchlist: user data unavailable for '{ItemName}'; skipping removal.",
                item.Name);
            return false;
        }

        // Verify at save time, never trust a favorite decision made before a
        // long evaluation: the user may have unfavorited manually in the
        // meantime, and recording that as a plugin removal would write a
        // tombstone that later clears played state on re-add. A failed
        // lookup also preserves tracking instead of removing blindly. (The
        // cached flag can stay stale after library scans, hence the fresh
        // library query when it says "not favorite".)
        if (!data.IsFavorite && IsFavoriteInLibrary(user, item.Id) != true)
        {
            return false;
        }

        // Only change the favorite flag. This avoids overwriting another
        // concurrent user-data update with a stale full snapshot.
        _userDataManager.SaveUserData(
            user,
            item,
            new UpdateUserItemDataDto { IsFavorite = false },
            UserDataSaveReason.UpdateUserRating);

        _logger.LogInformation(
            "Watchlist: removed {ItemType} '{ItemName}' from favorites for user '{UserName}'.",
            item.GetType().Name,
            item.Name,
            user.Username);

        return true;
    }

    private void LogWouldRemove(User user, BaseItem item)
    {
        _logger.LogInformation(
            "Watchlist dry run: would remove {ItemType} '{ItemName}' from favorites for user '{UserName}'.",
            item.GetType().Name,
            item.Name,
            user.Username);
    }

    /// <summary>
    /// Resolves whether an item should still be treated as a favorite.
    /// Agreement prunes or keeps without a query; disagreement falls back to a
    /// fresh library favorites query because the cached value can stay stale
    /// after a library scan.
    /// </summary>
    private bool IsCurrentlyFavorite(User user, BaseItem item, bool liveIsFavorite, bool? eventIsFavorite)
    {
        return FavoriteStatusResolver.ShouldTreatAsFavorite(
            liveIsFavorite,
            eventIsFavorite,
            () => IsFavoriteInLibrary(user, item.Id));
    }

    /// <summary>
    /// Checks the authoritative favorites listing for an item.
    /// </summary>
    /// <returns><c>true</c>/<c>false</c> for a definitive answer, or <see langword="null"/> when the query failed.</returns>
    private bool? IsFavoriteInLibrary(User user, Guid itemId)
    {
        try
        {
            // Scope the authoritative query to the item being checked instead
            // of listing every favorite in the library.
            var favorites = _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                ItemIds = [itemId],
                IsFavorite = true,
                IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Movie, Jellyfin.Data.Enums.BaseItemKind.Series, Jellyfin.Data.Enums.BaseItemKind.Season],
                Recursive = true,
                Limit = 1
            });

            return favorites.Count > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Unknown, not "favorite": callers that treat tracking as
            // preserved (FavoriteStatusResolver) map null to keep-tracking,
            // while Unfavorite maps null to skip-removal. Returning true
            // here would make Unfavorite remove blindly after a failure.
            _logger.LogWarning(
                ex,
                "Watchlist: favorites query failed; preserving tracking instead of pruning.");
            return null;
        }
    }

    private bool IsExempt(BaseItem item, WatchlistOptions options)
    {
        if (ExemptTagMatcher.Matches(item.Tags, options.ExemptTag))
        {
            return true;
        }

        // Seasons often carry no tags of their own: a tag placed on the
        // parent series must also protect a favorited season of that series.
        if (item is Season season)
        {
            var parentSeriesId = season.SeriesId != Guid.Empty ? season.SeriesId : season.ParentId;
            if (parentSeriesId != Guid.Empty)
            {
                try
                {
                    var parent = _libraryManager.GetItemById(parentSeriesId);
                    return parent is not null && ExemptTagMatcher.Matches(parent.Tags, options.ExemptTag);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Fail closed: a transient lookup failure must not make an
                    // exempt-via-parent season removable on this pass. Callers'
                    // per-item/per-change catches preserve tracking.
                    _logger.LogWarning(ex, "Watchlist: failed to read parent series of season '{SeasonName}' for exempt-tag check; skipping this pass.", season.Name);
                    throw;
                }
            }
        }

        return false;
    }

    private static SeriesObservation ToObservation(CompletionResult result)
    {
        return new SeriesObservation(
            result.IsComplete,
            result.EpisodeCount,
            result.LatestSeasonNumber,
            result.ContentFingerprint ?? string.Empty);
    }

    private static SeasonObservation ToSeasonObservation(CompletionResult result)
    {
        return new SeasonObservation(
            result.IsComplete,
            result.EpisodeCount,
            result.LatestSeasonNumber,
            result.ContentFingerprint ?? string.Empty);
    }

    private void LogWouldReset(User user, BaseItem item)
    {
        _logger.LogInformation(
            "Watchlist dry run: would reset {ItemType} '{ItemName}' for user '{UserName}' to start a rewatch.",
            item.GetType().Name,
            item.Name,
            user.Username);
    }

    private void PruneDeletedTombstones(User user)
    {
        try
        {
            _stateStore.PruneRemovedForMissingItems(user.Id, id => _libraryManager.GetItemById(id) is not null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "Watchlist: failed to prune tombstones for deleted items for user '{UserName}'; keeping them for the next scan.",
                user.Username);
        }
    }

    private bool TryResetMovieOnReadd(User user, Movie movie, WatchlistOptions options, bool currentPlayed)
    {
        if (_stateStore.GetRemoved(user.Id, movie.Id) is null)
        {
            return false;
        }

        try
        {
            return TryResetMovieOnReaddCore(user, movie, options, currentPlayed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Watchlist: failed to evaluate rewatch reset for movie '{MovieName}' for user '{UserName}'; keeping the reset pending.",
                movie.Name,
                user.Username);
            _stateStore.SetRemovedPending(user.Id, movie.Id, true);
            return true;
        }
    }

    private bool TryResetMovieOnReaddCore(User user, Movie movie, WatchlistOptions options, bool currentPlayed)
    {
        var tombstone = _stateStore.GetRemoved(user.Id, movie.Id);
        if (tombstone is null)
        {
            return false;
        }

        if (!options.EnableRewatch || !options.AutoRemoveMovies || IsExempt(movie, options))
        {
            _stateStore.RemoveRemoved(user.Id, movie.Id);
            return true;
        }

        if (!ResetPolicy.ShouldResetMovie(currentPlayed, true, options.EnableRewatch, options.AutoRemoveMovies, IsExempt(movie, options)))
        {
            _stateStore.RemoveRemoved(user.Id, movie.Id);
            return false;
        }

        if (options.DryRun)
        {
            LogWouldReset(user, movie);
            _stateStore.SetRemovedPending(user.Id, movie.Id, true);
            return true;
        }

        if (!ConfirmResetStillWanted(user, movie, options))
        {
            _stateStore.SetRemovedPending(user.Id, movie.Id, true);
            return true;
        }

        try
        {
            movie.MarkUnplayed(user);
            if (!ClearFolderPlayedState(user, movie))
            {
                _logger.LogWarning("Watchlist: failed to fully reset movie '{MovieName}' for user '{UserName}'; will retry.", movie.Name, user.Username);
                _stateStore.SetRemovedPending(user.Id, movie.Id, true);
                return true;
            }

            var afterReset = _userDataManager.GetUserData(user, movie);
            if (afterReset is null || afterReset.Played)
            {
                _logger.LogWarning("Watchlist: movie '{MovieName}' for user '{UserName}' still appears played after a reset attempt; keeping the reset pending.", movie.Name, user.Username);
                _stateStore.SetRemovedPending(user.Id, movie.Id, true);
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, movie.Id);
            _stateStore.SetMoviePlayed(user.Id, movie.Id, false);
            _logger.LogInformation(
                "Watchlist: reset {ItemType} '{ItemName}' for user '{UserName}' to start a rewatch.",
                nameof(Movie),
                movie.Name,
                user.Username);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watchlist: failed to reset movie '{MovieName}' for user '{UserName}'; will retry.", movie.Name, user.Username);
            _stateStore.SetRemovedPending(user.Id, movie.Id, true);
            return true;
        }
    }

    private bool TryResetSeasonOnReadd(User user, Season season, WatchlistOptions options)
    {
        if (_stateStore.GetRemoved(user.Id, season.Id) is null)
        {
            return false;
        }

        try
        {
            return TryResetSeasonOnReaddCore(user, season, options);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Watchlist: failed to evaluate rewatch reset for season '{SeasonName}' for user '{UserName}'; keeping the reset pending.",
                season.Name,
                user.Username);
            _stateStore.SetRemovedPending(user.Id, season.Id, true);
            return true;
        }
    }

    private bool TryResetSeasonOnReaddCore(User user, Season season, WatchlistOptions options)
    {
        var tombstone = _stateStore.GetRemoved(user.Id, season.Id);
        if (tombstone is null)
        {
            return false;
        }

        if (!options.EnableRewatch || !options.AutoRemoveSeasons || IsExempt(season, options))
        {
            _stateStore.RemoveRemoved(user.Id, season.Id);
            return true;
        }

        if (options.WaitForAiring)
        {
            var airing = GetSeasonAiring(user, season, options);
            if (airing.IsUnknown)
            {
                // Cannot tell whether resetting is safe: keep the tombstone
                // pending and let a later scan retry.
                _stateStore.SetRemovedPending(user.Id, season.Id, true);
                return true;
            }

            if (airing.IsAiring)
            {
                var airingBaseline = EvaluateSeason(user, season, options);
                if (airingBaseline.IsUnknown)
                {
                    _stateStore.SetRemovedPending(user.Id, season.Id, true);
                    return true;
                }

                _stateStore.RemoveRemoved(user.Id, season.Id);
                _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(airingBaseline));
                _logger.LogInformation(
                    "Watchlist: re-added season '{SeasonName}' for user '{UserName}' is still airing; keeping progress instead of resetting.",
                    season.Name,
                    user.Username);
                return true;
            }
        }

        var fullyWatched = EvaluateSeason(user, season, options);
        if (fullyWatched.IsUnknown)
        {
            _stateStore.SetRemovedPending(user.Id, season.Id, true);
            return true;
        }

        if (!ResetPolicy.ShouldResetCompletion(fullyWatched, true, options.EnableRewatch, options.AutoRemoveSeasons, IsExempt(season, options)))
        {
            var post = EvaluateSeason(user, season, options);
            if (post.IsUnknown)
            {
                _stateStore.SetRemovedPending(user.Id, season.Id, true);
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, season.Id);
            _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(post));
            return true;
        }

        if (options.DryRun)
        {
            LogWouldReset(user, season);
            _stateStore.SetRemovedPending(user.Id, season.Id, true);
            return true;
        }

        if (!ConfirmResetStillWanted(user, season, options))
        {
            _stateStore.SetRemovedPending(user.Id, season.Id, true);
            return true;
        }

        try
        {
            if (!ResetFolderPlayedState(user, season))
            {
                _logger.LogWarning("Watchlist: failed to fully reset season '{SeasonName}' for user '{UserName}'; will retry.", season.Name, user.Username);
                _stateStore.SetRemovedPending(user.Id, season.Id, true);
                return true;
            }

            var post = EvaluateSeason(user, season, options);
            if (post.IsUnknown || post.IsComplete)
            {
                // Clearing did not take effect (or cannot be verified): keep
                // the tombstone pending instead of forcing an incomplete
                // baseline that the next scan would read as a completion
                // transition and remove the season again.
                _logger.LogWarning("Watchlist: season '{SeasonName}' for user '{UserName}' still appears fully watched after a reset attempt; keeping the reset pending.", season.Name, user.Username);
                _stateStore.SetRemoved(user.Id, season.Id, nameof(WatchlistItemKind.Season), pendingReset: true);
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, season.Id);
            _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(post));
            RecomputeSeriesScopeAfterSeasonReset(user, season, options);
            _logger.LogInformation(
                "Watchlist: reset {ItemType} '{ItemName}' for user '{UserName}' to start a rewatch.",
                nameof(Season),
                season.Name,
                user.Username);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watchlist: failed to reset season '{SeasonName}' for user '{UserName}'; will retry.", season.Name, user.Username);
            _stateStore.SetRemovedPending(user.Id, season.Id, true);
            return true;
        }
    }

    private bool TryResetSeriesOnReadd(User user, Series series, WatchlistOptions options)
    {
        if (_stateStore.GetRemoved(user.Id, series.Id) is null)
        {
            return false;
        }

        try
        {
            return TryResetSeriesOnReaddCore(user, series, options);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Watchlist: failed to evaluate rewatch reset for series '{SeriesName}' for user '{UserName}'; keeping the reset pending.",
                series.Name,
                user.Username);
            _stateStore.SetRemovedPending(user.Id, series.Id, true);
            return true;
        }
    }

    private bool TryResetSeriesOnReaddCore(User user, Series series, WatchlistOptions options)
    {
        var tombstone = _stateStore.GetRemoved(user.Id, series.Id);
        if (tombstone is null)
        {
            return false;
        }

        if (!options.EnableRewatch || !options.AutoRemoveSeries || IsExempt(series, options))
        {
            _stateStore.RemoveRemoved(user.Id, series.Id);
            return true;
        }

        if (options.WaitForAiring)
        {
            var resetBlocked = IsSeriesResetBlocked(user, series, options, out var airingUnknown);
            if (airingUnknown)
            {
                // Unknown airing state must not forfeit the reset: keep the
                // tombstone pending and retry on a later scan/event.
                _stateStore.SetRemovedPending(user.Id, series.Id, true);
                return true;
            }

            if (resetBlocked)
            {
                // Evaluate before dropping the tombstone so a throwing read
                // preserves it (pending scans retry the reset later).
                var airingBaseline = EvaluateSeries(user, series, options);
                if (airingBaseline.IsUnknown)
                {
                    _stateStore.SetRemovedPending(user.Id, series.Id, true);
                    return true;
                }

                _stateStore.RemoveRemoved(user.Id, series.Id);
                _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(airingBaseline));
                _logger.LogInformation(
                    "Watchlist: re-added series '{SeriesName}' for user '{UserName}' is still airing; keeping progress instead of resetting.",
                    series.Name,
                    user.Username);
                return true;
            }
        }

        var fullyWatched = EvaluateSeriesFullyWatched(user, series, options);
        if (fullyWatched.IsUnknown)
        {
            _stateStore.SetRemovedPending(user.Id, series.Id, true);
            return true;
        }

        if (!ResetPolicy.ShouldResetCompletion(fullyWatched, true, options.EnableRewatch, options.AutoRemoveSeries, IsExempt(series, options)))
        {
            var post = EvaluateSeries(user, series, options);
            if (post.IsUnknown)
            {
                _stateStore.SetRemovedPending(user.Id, series.Id, true);
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, series.Id);
            _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(post));
            RecomputeSeasonsAfterSeriesReset(user, series, options);
            if (fullyWatched.EpisodeCount > 0 && !fullyWatched.IsComplete)
            {
                _logger.LogInformation(
                    "Watchlist: re-added series '{SeriesName}' for user '{UserName}' is not fully watched; rewatch a specific season to reset it.",
                    series.Name,
                    user.Username);
            }

            return true;
        }

        if (options.DryRun)
        {
            LogWouldReset(user, series);
            _stateStore.SetRemovedPending(user.Id, series.Id, true);
            return true;
        }

        if (!ConfirmResetStillWanted(user, series, options))
        {
            _stateStore.SetRemovedPending(user.Id, series.Id, true);
            return true;
        }

        try
        {
            if (!ResetFolderPlayedState(user, series))
            {
                _logger.LogWarning("Watchlist: failed to fully reset series '{SeriesName}' for user '{UserName}'; will retry.", series.Name, user.Username);
                _stateStore.SetRemovedPending(user.Id, series.Id, true);
                return true;
            }

            var literal = EvaluateSeriesFullyWatched(user, series, options);
            if (literal.IsUnknown || literal.IsComplete)
            {
                _stateStore.SetRemoved(user.Id, series.Id, nameof(WatchlistItemKind.Series), pendingReset: true);
                return true;
            }

            var post = EvaluateSeries(user, series, options);
            if (post.IsUnknown)
            {
                _stateStore.SetRemoved(user.Id, series.Id, nameof(WatchlistItemKind.Series), pendingReset: true);
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, series.Id);
            _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(post));
            RecomputeSeasonsAfterSeriesReset(user, series, options);
            _logger.LogInformation(
                "Watchlist: reset {ItemType} '{ItemName}' for user '{UserName}' to start a rewatch.",
                nameof(Series),
                series.Name,
                user.Username);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watchlist: failed to reset series '{SeriesName}' for user '{UserName}'; will retry.", series.Name, user.Username);
            _stateStore.SetRemovedPending(user.Id, series.Id, true);
            return true;
        }
    }

    private bool TryResetPendingMovieInScan(User user, Movie movie, WatchlistOptions options)
    {
        var tombstone = _stateStore.GetRemoved(user.Id, movie.Id);
        if (tombstone is null)
        {
            return false;
        }

        if (!tombstone.PendingReset)
        {
            _stateStore.RemoveRemoved(user.Id, movie.Id);
            return false;
        }

        if (!options.EnableRewatch || !options.AutoRemoveMovies || IsExempt(movie, options))
        {
            _stateStore.RemoveRemoved(user.Id, movie.Id);
            return true;
        }

        var data = _userDataManager.GetUserData(user, movie);
        if (data is null)
        {
            // Unknown play state is not "not played": dropping the tombstone
            // and baselining false here would make the next successful scan
            // remove the movie instead of resetting it.
            _logger.LogWarning("Watchlist: user data unavailable for movie '{MovieName}' for user '{UserName}'; keeping the pending rewatch reset.", movie.Name, user.Username);
            return true;
        }

        var played = data.Played;
        if (!played)
        {
            _stateStore.RemoveRemoved(user.Id, movie.Id);
            _stateStore.SetMoviePlayed(user.Id, movie.Id, false);
            return true;
        }

        if (options.DryRun)
        {
            LogWouldReset(user, movie);
            return true;
        }

        if (!ConfirmResetStillWanted(user, movie, options))
        {
            return true;
        }

        try
        {
            movie.MarkUnplayed(user);
            if (!ClearFolderPlayedState(user, movie))
            {
                _logger.LogWarning("Watchlist: failed to fully reset movie '{MovieName}' for user '{UserName}'; will retry.", movie.Name, user.Username);
                return true;
            }

            var afterReset = _userDataManager.GetUserData(user, movie);
            if (afterReset is null || afterReset.Played)
            {
                _logger.LogWarning("Watchlist: movie '{MovieName}' for user '{UserName}' still appears played after a reset attempt; keeping the reset pending.", movie.Name, user.Username);
                _stateStore.SetRemovedPending(user.Id, movie.Id, true);
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, movie.Id);
            _stateStore.SetMoviePlayed(user.Id, movie.Id, false);
            _logger.LogInformation(
                "Watchlist: reset {ItemType} '{ItemName}' for user '{UserName}' to start a rewatch.",
                nameof(Movie),
                movie.Name,
                user.Username);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watchlist: failed to reset movie '{MovieName}' for user '{UserName}'; will retry.", movie.Name, user.Username);
            return true;
        }
    }

    private bool TryResetPendingSeasonInScan(User user, Season season, WatchlistOptions options)
    {
        var tombstone = _stateStore.GetRemoved(user.Id, season.Id);
        if (tombstone is null)
        {
            return false;
        }

        if (!tombstone.PendingReset)
        {
            _stateStore.RemoveRemoved(user.Id, season.Id);
            return false;
        }

        if (!options.EnableRewatch || !options.AutoRemoveSeasons || IsExempt(season, options))
        {
            var post = EvaluateSeason(user, season, options);
            if (post.IsUnknown)
            {
                // Keep the tombstone until evaluation works again.
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, season.Id);
            _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(post));
            return true;
        }

        if (options.WaitForAiring)
        {
            var pendingAiring = GetSeasonAiring(user, season, options);
            if (pendingAiring.IsUnknown)
            {
                return true;
            }

            if (pendingAiring.IsAiring)
            {
                var airingBaseline = EvaluateSeason(user, season, options);
                if (airingBaseline.IsUnknown)
                {
                    return true;
                }

                _stateStore.RemoveRemoved(user.Id, season.Id);
                _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(airingBaseline));
                _logger.LogInformation(
                    "Watchlist: re-added season '{SeasonName}' for user '{UserName}' is still airing; keeping progress instead of resetting.",
                    season.Name,
                    user.Username);
                return true;
            }
        }

        var fullyWatched = EvaluateSeason(user, season, options);
        if (fullyWatched.IsUnknown)
        {
            return true;
        }

        if (!fullyWatched.IsComplete)
        {
            _stateStore.RemoveRemoved(user.Id, season.Id);
            _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(fullyWatched));
            return true;
        }

        if (options.DryRun)
        {
            LogWouldReset(user, season);
            return true;
        }

        if (!ConfirmResetStillWanted(user, season, options))
        {
            return true;
        }

        try
        {
            if (!ResetFolderPlayedState(user, season))
            {
                _logger.LogWarning("Watchlist: failed to fully reset season '{SeasonName}' for user '{UserName}'; will retry.", season.Name, user.Username);
                return true;
            }

            var post = EvaluateSeason(user, season, options);
            if (post.IsUnknown || post.IsComplete)
            {
                _logger.LogWarning("Watchlist: season '{SeasonName}' for user '{UserName}' still appears fully watched after a reset attempt; keeping the reset pending.", season.Name, user.Username);
                _stateStore.SetRemoved(user.Id, season.Id, nameof(WatchlistItemKind.Season), pendingReset: true);
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, season.Id);
            _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(post));
            RecomputeSeriesScopeAfterSeasonReset(user, season, options);
            _logger.LogInformation(
                "Watchlist: reset {ItemType} '{ItemName}' for user '{UserName}' to start a rewatch.",
                nameof(Season),
                season.Name,
                user.Username);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watchlist: failed to reset season '{SeasonName}' for user '{UserName}'; will retry.", season.Name, user.Username);
            return true;
        }
    }

    private bool TryResetPendingSeriesInScan(User user, Series series, WatchlistOptions options)
    {
        var tombstone = _stateStore.GetRemoved(user.Id, series.Id);
        if (tombstone is null)
        {
            return false;
        }

        if (!tombstone.PendingReset)
        {
            // Evaluate before dropping the tombstone: a throwing evaluation
            // must preserve both the tombstone and any baseline.
            var current = EvaluateSeries(user, series, options);
            if (current.IsUnknown)
            {
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, series.Id);
            _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(current));
            return true;
        }

        if (!options.EnableRewatch || !options.AutoRemoveSeries || IsExempt(series, options))
        {
            var postExempt = EvaluateSeries(user, series, options);
            if (postExempt.IsUnknown)
            {
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, series.Id);
            _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(postExempt));
            return true;
        }

        if (options.WaitForAiring)
        {
            var resetBlocked = IsSeriesResetBlocked(user, series, options, out var airingUnknown);
            if (airingUnknown)
            {
                // Unknown airing state must not forfeit the reset: keep the
                // tombstone pending and retry on a later scan/event.
                _stateStore.SetRemovedPending(user.Id, series.Id, true);
                return true;
            }

            if (resetBlocked)
            {
                // Evaluate before dropping the tombstone so a throwing read
                // preserves it (pending scans retry the reset later).
                var airingBaseline = EvaluateSeries(user, series, options);
                if (airingBaseline.IsUnknown)
                {
                    _stateStore.SetRemovedPending(user.Id, series.Id, true);
                    return true;
                }

                _stateStore.RemoveRemoved(user.Id, series.Id);
                _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(airingBaseline));
                _logger.LogInformation(
                    "Watchlist: re-added series '{SeriesName}' for user '{UserName}' is still airing; keeping progress instead of resetting.",
                    series.Name,
                    user.Username);
                return true;
            }
        }

        var fullyWatched = EvaluateSeriesFullyWatched(user, series, options);
        if (fullyWatched.IsUnknown)
        {
            return true;
        }

        if (!fullyWatched.IsComplete)
        {
            var post = EvaluateSeries(user, series, options);
            if (post.IsUnknown)
            {
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, series.Id);
            _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(post));
            RecomputeSeasonsAfterSeriesReset(user, series, options);
            return true;
        }

        if (options.DryRun)
        {
            LogWouldReset(user, series);
            return true;
        }

        if (!ConfirmResetStillWanted(user, series, options))
        {
            return true;
        }

        try
        {
            if (!ResetFolderPlayedState(user, series))
            {
                _logger.LogWarning("Watchlist: failed to fully reset series '{SeriesName}' for user '{UserName}'; will retry.", series.Name, user.Username);
                return true;
            }

            var literal = EvaluateSeriesFullyWatched(user, series, options);
            if (literal.IsUnknown || literal.IsComplete)
            {
                _stateStore.SetRemoved(user.Id, series.Id, nameof(WatchlistItemKind.Series), pendingReset: true);
                return true;
            }

            var post = EvaluateSeries(user, series, options);
            if (post.IsUnknown)
            {
                _stateStore.SetRemoved(user.Id, series.Id, nameof(WatchlistItemKind.Series), pendingReset: true);
                return true;
            }

            _stateStore.RemoveRemoved(user.Id, series.Id);
            _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(post));
            RecomputeSeasonsAfterSeriesReset(user, series, options);
            _logger.LogInformation(
                "Watchlist: reset {ItemType} '{ItemName}' for user '{UserName}' to start a rewatch.",
                nameof(Series),
                series.Name,
                user.Username);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watchlist: failed to reset series '{SeriesName}' for user '{UserName}'; will retry.", series.Name, user.Username);
            return true;
        }
    }

    private bool ResetFolderPlayedState(User user, BaseItem folder)
    {
        if (folder is MediaBrowser.Controller.Entities.Folder f)
        {
            f.MarkUnplayed(user);
        }
        else if (folder is Movie m)
        {
            m.MarkUnplayed(user);
        }

        return ClearFolderPlayedState(user, folder);
    }

    internal bool ClearFolderPlayedState(User user, BaseItem item)
    {
        try
        {
            var data = _userDataManager.GetUserData(user, item);
            if (data is null)
            {
                // No recorded user data: nothing played to clear.
                return true;
            }

            if (!data.Played && data.PlayCount == 0 && data.PlaybackPositionTicks == 0)
            {
                return true;
            }

            // Targeted update: the user data manager re-reads the current row
            // and applies only these fields. Saving a stale full snapshot here
            // would overwrite concurrent rating/favorite/progress changes.
            _userDataManager.SaveUserData(
                user,
                item,
                new UpdateUserItemDataDto
                {
                    Played = false,
                    PlayCount = 0,
                    PlaybackPositionTicks = 0
                },
                UserDataSaveReason.TogglePlayed);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Callers treat a failed clear as a failed reset and keep the
            // tombstone pending, so this must be visible, not Debug-only.
            _logger.LogWarning(ex, "Watchlist: failed to clear played state for '{ItemName}'.", item.Name);
            return false;
        }
    }

    private void RecomputeSeriesScopeAfterSeasonReset(User user, Season season, WatchlistOptions options)
    {
        try
        {
            Series? series = null;
            try
            {
                var seriesId = season.SeriesId;
                if (seriesId == Guid.Empty)
                {
                    seriesId = season.FindSeriesId();
                }

                if (seriesId != Guid.Empty)
                {
                    series = _libraryManager.GetItemById(seriesId) as Series;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(
                    ex,
                    "Watchlist: could not resolve the series of season '{SeasonName}' after a reset.",
                    season.Name);
                series = null;
            }

            if (series is null)
            {
                return;
            }

            var seriesData = _userDataManager.GetUserData(user, series);
            if (seriesData is not null && IsCurrentlyFavorite(user, series, seriesData.IsFavorite, eventIsFavorite: null))
            {
                var post = EvaluateSeries(user, series, options);
                if (!post.IsUnknown)
                {
                    _stateStore.SetSeriesObservation(user.Id, series.Id, ToObservation(post));
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Watchlist: failed to recompute series scope after season reset.");
        }
    }

    private void RecomputeSeasonsAfterSeriesReset(User user, Series series, WatchlistOptions options)
    {
        try
        {
            List<Season> seasons;
            try
            {
                seasons = series.GetSeasons(user, new DtoOptions(false)).OfType<Season>().ToList();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(
                    ex,
                    "Watchlist: failed to read seasons of series '{SeriesName}' after a reset.",
                    series.Name);
                return;
            }

            foreach (var season in seasons)
            {
                try
                {
                    var data = _userDataManager.GetUserData(user, season);
                    if (data is null || !IsCurrentlyFavorite(user, season, data.IsFavorite, eventIsFavorite: null))
                    {
                        continue;
                    }

                    var post = EvaluateSeason(user, season, options);
                    if (!post.IsUnknown)
                    {
                        _stateStore.SetSeasonObservation(user.Id, season.Id, ToSeasonObservation(post));
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(
                        ex,
                        "Watchlist: failed to recompute season '{SeasonName}' after resetting series '{SeriesName}'.",
                        season.Name,
                        series.Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Watchlist: failed to recompute seasons after series reset.");
        }
    }
}
