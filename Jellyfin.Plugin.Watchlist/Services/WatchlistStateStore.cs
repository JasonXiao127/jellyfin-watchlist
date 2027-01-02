using System.Globalization;
using System.Text.Json;
using Jellyfin.Plugin.Watchlist.Logic;
using Jellyfin.Plugin.Watchlist.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Watchlist.Services;

/// <summary>
/// Thread-safe, JSON-backed observations about favorite movies and series.
/// The Favorites themselves remain the source of truth; this store only records
/// what was observed the last time the plugin looked at an item.
/// </summary>
public sealed class WatchlistStateStore
{
    private const int CurrentSchemaVersion = 2;
    private const int MinimumSupportedSchemaVersion = 1;
    private static readonly TimeSpan RemovalTombstoneLifetime = TimeSpan.FromDays(90);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _directory;
    private readonly string _filePath;
    private readonly ILogger<WatchlistStateStore> _logger;
    private readonly object _sync = new();
    private readonly object _saveSync = new();

    private WatchlistState? _state;
    private bool _loaded;

    /// <summary>
    /// Initializes a new instance of the <see cref="WatchlistStateStore"/> class.
    /// </summary>
    /// <param name="dataPath">The Jellyfin data directory.</param>
    /// <param name="logger">The logger.</param>
    public WatchlistStateStore(string dataPath, ILogger<WatchlistStateStore> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataPath);
        ArgumentNullException.ThrowIfNull(logger);

        _directory = Path.Combine(dataPath, "watchlist");
        _filePath = Path.Combine(_directory, "state.json");
        _logger = logger;
    }

    /// <summary>
    /// Clears series observations when the options that affect series completion
    /// decisions change. Movie and season observations do not depend on those rules
    /// and are preserved. Removal tombstones are always preserved; reset checks
    /// re-validate live state and configuration.
    /// </summary>
    /// <param name="optionsSignature">The current options signature.</param>
    public void EnsureOptions(string optionsSignature)
    {
        ArgumentNullException.ThrowIfNull(optionsSignature);

        // Hold the save lock across snapshot capture and disk write so two
        // writers cannot persist snapshots out of order (older state
        // overwriting newer state). Memory reads/writes still proceed only
        // during the short snapshot capture, not during disk I/O.
        lock (_saveSync)
        {
            string json;
            lock (_sync)
            {
                var state = EnsureLoadedLocked();
                if (string.Equals(state.OptionsSignature, optionsSignature, StringComparison.Ordinal))
                {
                    return;
                }

                if (state.Users.Count > 0)
                {
                    _logger.LogInformation(
                        "Watchlist: completion options changed from '{Old}' to '{New}'; clearing series observations.",
                        state.OptionsSignature,
                        optionsSignature);
                }

                foreach (var user in state.Users.Values)
                {
                    user.Series.Clear();
                }

                foreach (var key in state.Users
                    .Where(entry => entry.Value.Movies.Count == 0 && entry.Value.Series.Count == 0 && entry.Value.Seasons.Count == 0 && entry.Value.Removed.Count == 0)
                    .Select(entry => entry.Key)
                    .ToList())
                {
                    state.Users.Remove(key);
                }

                state.OptionsSignature = optionsSignature;
                state.SchemaVersion = CurrentSchemaVersion;
                json = JsonSerializer.Serialize(state, JsonOptions);
            }

            if (!WriteStateFileLocked(json))
            {
                _logger.LogWarning("Watchlist: clearing series observations could not be persisted; changes remain in memory only.");
            }
        }
    }

    /// <summary>
    /// Gets the last observed play state of a favorite movie.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The movie id.</param>
    /// <returns>The observed play state, or null when the movie has not been observed.</returns>
    public bool? GetMoviePlayed(Guid userId, Guid itemId)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            if (user is null || !user.Movies.TryGetValue(Key(itemId), out var movie) || movie is null)
            {
                return null;
            }

            return movie.Played;
        }
    }

    /// <summary>
    /// Gets the last observed completion state of a favorite series.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The series id.</param>
    /// <returns>The observation, or null when the series has not been observed.</returns>
    public SeriesObservation? GetSeriesObservation(Guid userId, Guid itemId)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            if (user is null || !user.Series.TryGetValue(Key(itemId), out var series) || series is null)
            {
                return null;
            }

            return new SeriesObservation(
                series.Complete,
                series.EpisodeCount,
                series.LatestSeasonNumber,
                series.ContentFingerprint ?? string.Empty);
        }
    }

    /// <summary>
    /// Gets the last observed completion state of a favorite season.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The season id.</param>
    /// <returns>The observation, or null when the season has not been observed.</returns>
    public SeasonObservation? GetSeasonObservation(Guid userId, Guid itemId)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            if (user is null || !user.Seasons.TryGetValue(Key(itemId), out var season) || season is null)
            {
                return null;
            }

            return new SeasonObservation(
                season.Complete,
                season.EpisodeCount,
                season.SeasonNumber,
                season.ContentFingerprint ?? string.Empty);
        }
    }

    /// <summary>
    /// Records the play state of a favorite movie.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The movie id.</param>
    /// <param name="played">Whether the movie is played.</param>
    public void SetMoviePlayed(Guid userId, Guid itemId, bool played)
    {
        lock (_sync)
        {
            var user = GetOrCreateUserLocked(userId);
            user.Movies[Key(itemId)] = new MovieWatchState { Played = played };
        }
    }

    /// <summary>
    /// Records the completion state of a favorite series.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The series id.</param>
    /// <param name="observation">The observation.</param>
    public void SetSeriesObservation(Guid userId, Guid itemId, SeriesObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        lock (_sync)
        {
            var user = GetOrCreateUserLocked(userId);
            user.Series[Key(itemId)] = new SeriesWatchState
            {
                Complete = observation.Complete,
                EpisodeCount = observation.EpisodeCount,
                LatestSeasonNumber = observation.LatestSeasonNumber,
                ContentFingerprint = observation.ContentFingerprint ?? string.Empty
            };
        }
    }

    /// <summary>
    /// Records the completion state of a favorite season.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The season id.</param>
    /// <param name="observation">The observation.</param>
    public void SetSeasonObservation(Guid userId, Guid itemId, SeasonObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        lock (_sync)
        {
            var user = GetOrCreateUserLocked(userId);
            user.Seasons[Key(itemId)] = new SeasonWatchState
            {
                Complete = observation.Complete,
                EpisodeCount = observation.EpisodeCount,
                SeasonNumber = observation.SeasonNumber,
                ContentFingerprint = observation.ContentFingerprint ?? string.Empty
            };
        }
    }

    /// <summary>
    /// Gets a removal tombstone.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The item id.</param>
    /// <returns>The tombstone, or null when absent.</returns>
    public RemovedWatchEntry? GetRemoved(Guid userId, Guid itemId)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            if (user is null || !user.Removed.TryGetValue(Key(itemId), out var entry) || entry is null)
            {
                return null;
            }

            return new RemovedWatchEntry
            {
                Kind = entry.Kind ?? string.Empty,
                RemovedAt = entry.RemovedAt,
                PendingReset = entry.PendingReset
            };
        }
    }

    /// <summary>
    /// Records a removal tombstone.
    /// </summary>
    public void SetRemoved(Guid userId, Guid itemId, string kind, bool pendingReset = false)
    {
        lock (_sync)
        {
            var user = GetOrCreateUserLocked(userId);
            user.Removed[Key(itemId)] = new RemovedWatchEntry
            {
                Kind = kind ?? string.Empty,
                RemovedAt = DateTime.UtcNow,
                PendingReset = pendingReset
            };
        }
    }

    /// <summary>
    /// Sets the pending-reset flag on an existing tombstone.
    /// </summary>
    public void SetRemovedPending(Guid userId, Guid itemId, bool pendingReset)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            if (user is not null && user.Removed.TryGetValue(Key(itemId), out var entry) && entry is not null)
            {
                entry.PendingReset = pendingReset;
            }
        }
    }

    /// <summary>
    /// Removes a removal tombstone.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The item id.</param>
    /// <returns><c>true</c> when a tombstone was removed; otherwise <c>false</c>.</returns>
    public bool RemoveRemoved(Guid userId, Guid itemId)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            return user is not null && user.Removed.Remove(Key(itemId));
        }
    }

    /// <summary>
    /// Removes tombstones for items that no longer exist in the library.
    /// Tombstones for unfavorited items are kept (normal post-removal state).
    /// </summary>
    public void PruneRemovedForMissingItems(Guid userId, Func<Guid, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(exists);

        // Probe existence outside the lock: the callback is a library-manager
        // database lookup, and holding _sync across it stalls every state
        // read/write behind database latency.
        List<Guid> ids;
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            if (user is null || user.Removed.Count == 0)
            {
                return;
            }

            ids = user.Removed.Keys
                .Where(key => Guid.TryParseExact(key, "N", out _))
                .Select(key => Guid.ParseExact(key, "N"))
                .ToList();
        }

        var missing = ids.Where(id => !exists(id)).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        lock (_sync)
        {
            var user = FindUserLocked(userId);
            if (user is null)
            {
                return;
            }

            foreach (var id in missing)
            {
                user.Removed.Remove(Key(id));
            }
        }
    }

    /// <summary>
    /// Removes tombstones older than the retention window. Pending resets are
    /// never expired: they are retried until the reset succeeds or the item
    /// leaves the library.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <returns>The number of tombstones removed.</returns>
    public int PruneExpiredTombstones(Guid userId, DateTime nowUtc)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            if (user is null || user.Removed.Count == 0)
            {
                return 0;
            }

            var cutoff = nowUtc - RemovalTombstoneLifetime;
            var removed = 0;
            foreach (var key in user.Removed.Keys.ToList())
            {
                var entry = user.Removed[key];
                if (entry is not null && !entry.PendingReset && entry.RemovedAt < cutoff)
                {
                    user.Removed.Remove(key);
                    removed++;
                }
            }

            return removed;
        }
    }

    /// <summary>
    /// Removes a movie observation.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The movie id.</param>
    /// <returns><c>true</c> when an observation was removed; otherwise <c>false</c>.</returns>
    public bool RemoveMovie(Guid userId, Guid itemId)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            return user is not null && user.Movies.Remove(Key(itemId));
        }
    }

    /// <summary>
    /// Removes a series observation.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The series id.</param>
    /// <returns><c>true</c> when an observation was removed; otherwise <c>false</c>.</returns>
    public bool RemoveSeries(Guid userId, Guid itemId)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            return user is not null && user.Series.Remove(Key(itemId));
        }
    }

    /// <summary>
    /// Removes a season observation.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The season id.</param>
    /// <returns><c>true</c> when an observation was removed; otherwise <c>false</c>.</returns>
    public bool RemoveSeason(Guid userId, Guid itemId)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            return user is not null && user.Seasons.Remove(Key(itemId));
        }
    }

    /// <summary>
    /// Removes an item observation of any kind. Tombstones are kept so a later
    /// re-add can still be distinguished from a first-time favorite.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The item id.</param>
    /// <returns><c>true</c> when any observation was removed; otherwise <c>false</c>.</returns>
    public bool RemoveItem(Guid userId, Guid itemId)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            if (user is null)
            {
                return false;
            }

            var key = Key(itemId);
            var removed = user.Movies.Remove(key);
            removed |= user.Series.Remove(key);
            removed |= user.Seasons.Remove(key);
            return removed;
        }
    }

    /// <summary>
    /// Removes observations and tombstones for an item that no longer exists in the library.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="itemId">The item id.</param>
    /// <returns><c>true</c> when any observation or tombstone was removed; otherwise <c>false</c>.</returns>
    public bool RemoveDeletedItem(Guid userId, Guid itemId)
    {
        lock (_sync)
        {
            var user = FindUserLocked(userId);
            if (user is null)
            {
                return false;
            }

            var key = Key(itemId);
            var removed = user.Movies.Remove(key);
            removed |= user.Series.Remove(key);
            removed |= user.Seasons.Remove(key);
            removed |= user.Removed.Remove(key);
            return removed;
        }
    }

    /// <summary>
    /// Removes all observations for a user.
    /// </summary>
    /// <param name="userId">The user id.</param>
    public void RemoveUser(Guid userId)
    {
        lock (_sync)
        {
            var state = EnsureLoadedLocked();
            state.Users.Remove(Key(userId));
        }
    }

    /// <summary>
    /// Removes observations for items that are no longer favorites.
    /// Tombstones are kept: an unfavorited item with a tombstone is the normal
    /// state after an auto-removal, and the tombstone is needed for re-add detection.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="favoriteMovieIds">The user's current favorite movie ids.</param>
    /// <param name="favoriteSeriesIds">The user's current favorite series ids.</param>
    /// <param name="favoriteSeasonIds">The user's current favorite season ids.</param>
    public void PruneUser(
        Guid userId,
        IReadOnlySet<Guid> favoriteMovieIds,
        IReadOnlySet<Guid> favoriteSeriesIds,
        IReadOnlySet<Guid>? favoriteSeasonIds = null)
    {
        ArgumentNullException.ThrowIfNull(favoriteMovieIds);
        ArgumentNullException.ThrowIfNull(favoriteSeriesIds);

        // An empty favorites result usually means the query ran before the
        // library was ready, not that the user unfavorited everything. Never
        // wipe observations in that case; the next non-empty scan prunes.
        // Accepted tradeoff: unfavoriting everything while the plugin was
        // down and re-favoriting an already-played item before the first
        // scan can resurrect a stale pre-downtime baseline. The event path
        // cannot see that history either, so this needs a downtime marker
        // in the state file to fix properly; until then it is documented
        // here and in the README limitations.
        if (favoriteMovieIds.Count == 0 && favoriteSeriesIds.Count == 0 && (favoriteSeasonIds is null || favoriteSeasonIds.Count == 0))
        {
            _logger.LogWarning("Watchlist: favorites query returned no items; skipping prune without changing state.");
            return;
        }

        lock (_sync)
        {
            var state = EnsureLoadedLocked();
            if (!state.Users.TryGetValue(Key(userId), out var user))
            {
                return;
            }

            var movieKeys = favoriteMovieIds.Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var seriesKeys = favoriteSeriesIds.Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var seasonKeys = (favoriteSeasonIds ?? new HashSet<Guid>()).Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var key in user.Movies.Keys.Where(key => !movieKeys.Contains(key)).ToList())
            {
                user.Movies.Remove(key);
            }

            foreach (var key in user.Series.Keys.Where(key => !seriesKeys.Contains(key)).ToList())
            {
                user.Series.Remove(key);
            }

            foreach (var key in user.Seasons.Keys.Where(key => !seasonKeys.Contains(key)).ToList())
            {
                user.Seasons.Remove(key);
            }

            if (user.Movies.Count == 0 && user.Series.Count == 0 && user.Seasons.Count == 0 && user.Removed.Count == 0)
            {
                state.Users.Remove(Key(userId));
            }
        }
    }

    /// <summary>
    /// Removes observations for users that no longer exist.
    /// </summary>
    /// <param name="userIds">The current user ids.</param>
    public void PruneUsers(IReadOnlySet<Guid> userIds)
    {
        ArgumentNullException.ThrowIfNull(userIds);

        // An empty user list usually means the user database was not ready,
        // not that every user was deleted. Never wipe all state in that case.
        if (userIds.Count == 0)
        {
            return;
        }

        lock (_sync)
        {
            var state = EnsureLoadedLocked();
            var keys = userIds.Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var key in state.Users.Keys.Where(key => !keys.Contains(key)).ToList())
            {
                state.Users.Remove(key);
            }
        }
    }

    /// <summary>
    /// Persists the current observations.
    /// </summary>
    /// <returns><c>true</c> when the state was written; <c>false</c> when it remains only in memory.</returns>
    public bool Save()
    {
        try
        {
            // Serialize snapshot capture and disk write as one critical
            // section. Disk latency stays outside _sync so state access is
            // not blocked, while stale snapshots cannot overwrite newer ones.
            lock (_saveSync)
            {
                string json;
                lock (_sync)
                {
                    var state = EnsureLoadedLocked();
                    state.SchemaVersion = CurrentSchemaVersion;
                    json = JsonSerializer.Serialize(state, JsonOptions);
                }

                return WriteStateFileLocked(json);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsTransientSaveFailure(ex))
        {
            // Load failures surface as false (not an exception) so callers
            // can log and continue with in-memory-only state.
            _logger.LogError(ex, "Watchlist: failed to load state before saving to {Path}; changes remain in memory only.", _filePath);
            return false;
        }
    }

    private bool WriteStateFileLocked(string json)
    {
        const int maxAttempts = 2;
        var tempPath = _filePath + ".tmp";

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                Directory.CreateDirectory(_directory);

                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                    stream.Write(bytes, 0, bytes.Length);

                    // Flush to disk before the rename so a crash cannot
                    // leave a zero-length state file behind the move.
                    stream.Flush(flushToDisk: true);
                }

                // Keep the last known-good copy next to the state file; the
                // next load recovers from it if state.json is corrupt. Never
                // copy a corrupt main file over a good backup (that happens
                // on the first save after backup recovery, when the corrupt
                // original is still in place).
                if (File.Exists(_filePath) && StateFileParses())
                {
                    File.Copy(_filePath, _filePath + ".bak", overwrite: true);
                    FsyncDirectory();
                }

                File.Move(tempPath, _filePath, overwrite: true);
                FsyncDirectory();
                return true;
            }
            catch (OperationCanceledException)
            {
                DeleteTempFile(tempPath);
                throw;
            }
            catch (Exception ex) when (IsTransientSaveFailure(ex) && attempt < maxAttempts)
            {
                DeleteTempFile(tempPath);
                _logger.LogWarning(
                    ex,
                    "Watchlist: transient failure saving state to {Path}; retrying once.",
                    _filePath);
            }
            catch (Exception ex)
            {
                DeleteTempFile(tempPath);
                _logger.LogError(
                    ex,
                    "Watchlist: failed to save state to {Path}; in-memory changes could not be persisted.",
                    _filePath);
                return false;
            }
        }

        return false;
    }

    private void FsyncDirectory()
    {
        // Best-effort: power loss can otherwise roll back the rename (or the
        // .bak copy) despite the file fsync. Directory handles are not
        // supported everywhere, so failures are debug-logged only.
        try
        {
            using var stream = new FileStream(_directory, FileMode.Open, FileAccess.Read);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Watchlist: could not fsync state directory {Path}.", _directory);
        }
    }

    private bool StateFileParses()
    {
        try
        {
            var json = File.ReadAllText(_filePath);
            var state = JsonSerializer.Deserialize<WatchlistState>(json, JsonOptions);
            return state is not null
                && (state.SchemaVersion == CurrentSchemaVersion || state.SchemaVersion == MinimumSupportedSchemaVersion);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Key(Guid id)
    {
        return id.ToString("N");
    }

    private WatchlistState EnsureLoadedLocked()
    {
        if (_loaded)
        {
            return _state!;
        }

        string? json;
        try
        {
            // Read directly instead of gating on File.Exists: Exists also
            // returns false on access/share errors, which would silently
            // treat an unreadable state file as empty and later overwrite it.
            using var stream = File.OpenRead(_filePath);
            using var reader = new StreamReader(stream);
            json = reader.ReadToEnd();
        }
        catch (FileNotFoundException)
        {
            json = null;
        }
        catch (DirectoryNotFoundException)
        {
            json = null;
        }
        catch (IOException ex)
        {
            // Transient read failure (lock, antivirus, network path): do not
            // mark loaded and do not overwrite the file. The caller sees an
            // exception and can retry on the next event or scan.
            _logger.LogWarning(ex, "Watchlist: failed to load state from {Path}; will retry.", _filePath);
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Watchlist: failed to load state from {Path}; will retry.", _filePath);
            throw;
        }

        if (json is not null)
        {
            WatchlistState? state = null;
            try
            {
                state = JsonSerializer.Deserialize<WatchlistState>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                // Corrupt JSON: preserve the file and recover from the
                // last-known-good backup when one parses.
                PreserveCorruptFileLocked();
                _logger.LogWarning(ex, "Watchlist: failed to parse state at {Path}; attempting backup recovery.", _filePath);
                state = TryLoadBackupLocked();
                if (state is not null)
                {
                    _state = state;
                    _loaded = true;
                    return _state;
                }
            }

            if (state is not null)
            {
                if (state.SchemaVersion == CurrentSchemaVersion || state.SchemaVersion == MinimumSupportedSchemaVersion)
                {
                    // Migrate v1 (movies + series only) to v2.
                    if (state.SchemaVersion == MinimumSupportedSchemaVersion)
                    {
                        state.SchemaVersion = CurrentSchemaVersion;
                    }

                    Normalize(state);
                    _state = state;
                    _loaded = true;
                    return _state;
                }

                // Unsupported schema or null payload: preserve the file for
                // inspection instead of overwriting it with empty state.
                PreserveCorruptFileLocked();
                _logger.LogWarning(
                    "Watchlist: ignoring state file with unsupported schema version at {Path}.",
                    _filePath);
                var backup = TryLoadBackupLocked();
                if (backup is not null)
                {
                    _state = backup;
                    _loaded = true;
                    return _state;
                }
            }
        }

        _state = new WatchlistState();
        _loaded = true;
        return _state;
    }

    private WatchlistState? TryLoadBackupLocked()
    {
        var backupPath = _filePath + ".bak";
        try
        {
            var json = File.ReadAllText(backupPath);
            var state = JsonSerializer.Deserialize<WatchlistState>(json, JsonOptions);
            if (state is not null
                && (state.SchemaVersion == CurrentSchemaVersion || state.SchemaVersion == MinimumSupportedSchemaVersion))
            {
                if (state.SchemaVersion == MinimumSupportedSchemaVersion)
                {
                    state.SchemaVersion = CurrentSchemaVersion;
                }

                Normalize(state);
                _logger.LogWarning("Watchlist: recovered state from backup at {Path}.", backupPath);
                return state;
            }
        }
        catch (Exception ex) when (ex is IOException and not FileNotFoundException and not DirectoryNotFoundException or UnauthorizedAccessException)
        {
            // Transient read failure: propagate so the caller retries the
            // load later instead of locking in empty state for the process.
            // A merely absent backup (FileNotFound) falls through to null.
            _logger.LogDebug(ex, "Watchlist: backup state at {Path} could not be read yet; will retry.", backupPath);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watchlist: backup state at {Path} could not be loaded.", backupPath);
        }

        return null;
    }

    private void PreserveCorruptFileLocked()
    {
        try
        {
            // Copy (not move) to a unique sibling so a second corruption in
            // the same second cannot collide, and cap retained backups.
            if (!File.Exists(_filePath))
            {
                return;
            }

            var backup = _filePath + ".corrupt-"
                + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N");
            File.Copy(_filePath, backup, overwrite: false);

            var backups = Directory.EnumerateFiles(_directory, "state.json.corrupt-*")
                .OrderByDescending(path => path, StringComparer.Ordinal)
                .ToList();
            foreach (var old in backups.Skip(5))
            {
                try
                {
                    File.Delete(old);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Watchlist: failed to delete old corrupt state backup {Path}.", old);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watchlist: failed to preserve corrupt state file at {Path}.", _filePath);
        }
    }

    private void Normalize(WatchlistState state)
    {
        state.Users ??= new Dictionary<string, UserWatchState>();
        state.Users = Rekey(state.Users);

        // Drop null user entries left by hand edits or partial corruption
        // instead of failing on every later access.
        foreach (var key in state.Users.Keys.Where(key => state.Users[key] is null).ToList())
        {
            state.Users.Remove(key);
        }

        foreach (var user in state.Users.Values)
        {
            user.Movies ??= new Dictionary<string, MovieWatchState>();
            user.Series ??= new Dictionary<string, SeriesWatchState>();
            user.Seasons ??= new Dictionary<string, SeasonWatchState>();
            user.Removed ??= new Dictionary<string, RemovedWatchEntry>();

            user.Movies = Rekey(user.Movies);
            user.Series = Rekey(user.Series);
            user.Seasons = Rekey(user.Seasons);
            user.Removed = Rekey(user.Removed);

            foreach (var key in user.Movies.Keys.Where(key => user.Movies[key] is null).ToList())
            {
                user.Movies.Remove(key);
            }

            foreach (var key in user.Series.Keys.Where(key => user.Series[key] is null).ToList())
            {
                user.Series.Remove(key);
            }

            foreach (var key in user.Seasons.Keys.Where(key => user.Seasons[key] is null).ToList())
            {
                user.Seasons.Remove(key);
            }

            foreach (var key in user.Removed.Keys.Where(key => user.Removed[key] is null).ToList())
            {
                user.Removed.Remove(key);
            }

            foreach (var series in user.Series.Values)
            {
                series.ContentFingerprint ??= string.Empty;
            }

            foreach (var season in user.Seasons.Values)
            {
                season.ContentFingerprint ??= string.Empty;
            }

            foreach (var removed in user.Removed.Values)
            {
                removed.Kind ??= string.Empty;
            }
        }
    }

    private Dictionary<string, TValue> Rekey<TValue>(Dictionary<string, TValue> entries)
    {
        // Keys are only ever written in "N" format. Re-key hand-edited
        // uppercase/dashed ids so the entry is not orphaned next to a new
        // lowercase entry for the same user/item (which nothing would prune).
        var result = new Dictionary<string, TValue>(entries.Count);
        foreach (var (key, value) in entries)
        {
            if (!Guid.TryParse(key, out var id))
            {
                _logger.LogWarning("Watchlist: dropping state entry with unparsable id '{Key}'.", key);
                continue;
            }

            var normalized = Key(id);
            if (!result.ContainsKey(normalized))
            {
                result[normalized] = value;
            }
        }

        return result;
    }

    private UserWatchState? FindUserLocked(Guid userId)
    {
        var state = EnsureLoadedLocked();
        return state.Users.TryGetValue(Key(userId), out var user) ? user : null;
    }

    private UserWatchState GetOrCreateUserLocked(Guid userId)
    {
        var state = EnsureLoadedLocked();
        var key = Key(userId);
        if (!state.Users.TryGetValue(key, out var user))
        {
            user = new UserWatchState();
            state.Users[key] = user;
        }

        return user;
    }

    private static bool IsTransientSaveFailure(Exception ex)
    {
        return ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
    }

    private void DeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watchlist: failed to delete temporary state file {Path}.", tempPath);
        }
    }
}
