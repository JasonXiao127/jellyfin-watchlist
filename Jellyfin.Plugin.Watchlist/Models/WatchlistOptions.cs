using Jellyfin.Plugin.Watchlist.Configuration;

namespace Jellyfin.Plugin.Watchlist.Models;

/// <summary>
/// A normalized snapshot of the plugin configuration used while processing an event.
/// </summary>
/// <param name="Mode">The series completion mode.</param>
/// <param name="ExcludeSpecials">Whether season zero episodes are ignored.</param>
/// <param name="TreatUnknownSeriesStatusAsEnded">Whether a missing series status counts as ended.</param>
/// <param name="AutoRemoveMovies">Whether played favorites are removed.</param>
/// <param name="AutoRemoveSeries">Whether completed series favorites are removed.</param>
/// <param name="AutoRemoveSeasons">Whether fully watched season favorites are removed.</param>
/// <param name="RemoveSeasonsWhenSeriesFavorited">Whether favorited seasons are removed when their series is added.</param>
/// <param name="EnableRewatch">Whether re-adding a removed item clears its played state.</param>
/// <param name="WaitForAiring">Whether complete but still-airing units stay until they finish airing.</param>
/// <param name="ExemptTag">An optional tag that protects an item from removal.</param>
/// <param name="DryRun">Whether removal is only logged.</param>
/// <param name="EnableReconciliation">Whether startup and scheduled scans run.</param>
public sealed record WatchlistOptions(
    CompletionMode Mode,
    bool ExcludeSpecials,
    bool TreatUnknownSeriesStatusAsEnded,
    bool AutoRemoveMovies,
    bool AutoRemoveSeries,
    bool AutoRemoveSeasons,
    bool RemoveSeasonsWhenSeriesFavorited,
    bool EnableRewatch,
    bool WaitForAiring,
    string ExemptTag,
    bool DryRun,
    bool EnableReconciliation)
{
    /// <summary>
    /// Creates normalized options from the plugin configuration.
    /// </summary>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="onWarning">Optional callback invoked when a stored value is invalid.</param>
    /// <returns>The normalized options.</returns>
    public static WatchlistOptions From(PluginConfiguration config, Action<string>? onWarning = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var mode = CompletionMode.EndedAndFullyWatched;
        var rawMode = config.CompletionMode?.Trim();
        var matchedMode = rawMode is null
            ? null
            : Enum.GetNames<CompletionMode>()
                .FirstOrDefault(name => string.Equals(name, rawMode, StringComparison.OrdinalIgnoreCase));
        if (matchedMode is null)
        {
            // Strip CR/LF so a hand-edited value cannot forge extra log lines.
            var shown = (config.CompletionMode ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            onWarning?.Invoke(
                $"Watchlist: invalid completion mode '{shown}'; using {CompletionMode.EndedAndFullyWatched}.");
        }
        else
        {
            mode = Enum.Parse<CompletionMode>(matchedMode);
        }

        return new WatchlistOptions(
            mode,
            config.ExcludeSpecials,
            config.TreatUnknownSeriesStatusAsEnded,
            config.AutoRemoveMovies,
            config.AutoRemoveSeries,
            config.AutoRemoveSeasons,
            config.RemoveSeasonsWhenSeriesFavorited,
            config.EnableRewatch,
            config.WaitForAiring,
            (config.ExemptTag ?? string.Empty).Trim(),
            config.DryRun,
            config.EnableReconciliation);
    }

    /// <summary>
    /// Gets a signature of the options that affect completion decisions.
    /// Removal-policy toggles (auto-remove switches, rewatch, airing guard,
    /// exempt tag, dry run, reconciliation) are deliberately excluded: they
    /// change what happens with a result, not the result itself.
    /// </summary>
    public string Signature => $"{Mode}|{ExcludeSpecials}|{TreatUnknownSeriesStatusAsEnded}";
}
