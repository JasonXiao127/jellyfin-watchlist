using Jellyfin.Plugin.Watchlist.Configuration;
using Jellyfin.Plugin.Watchlist.Models;

namespace Jellyfin.Plugin.Watchlist.Tests;

public sealed class WatchlistOptionsTests
{
    [Fact]
    public void From_ParsesCompletionMode()
    {
        var config = new PluginConfiguration { CompletionMode = "LatestSeasonWatched" };

        var options = WatchlistOptions.From(config);

        Assert.Equal(CompletionMode.LatestSeasonWatched, options.Mode);
    }

    [Fact]
    public void From_InvalidCompletionMode_FallsBackToDefault()
    {
        var config = new PluginConfiguration { CompletionMode = "SomethingElse" };

        var options = WatchlistOptions.From(config);

        Assert.Equal(CompletionMode.EndedAndFullyWatched, options.Mode);
    }

    [Fact]
    public void From_InvalidCompletionMode_ReportsWarning()
    {
        var config = new PluginConfiguration { CompletionMode = "SomethingElse" };
        string? warning = null;

        var options = WatchlistOptions.From(config, message => warning = message);

        Assert.Equal(CompletionMode.EndedAndFullyWatched, options.Mode);
        Assert.NotNull(warning);
        Assert.Contains("SomethingElse", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void From_ValidCompletionMode_DoesNotWarn()
    {
        var config = new PluginConfiguration { CompletionMode = "CaughtUp" };
        string? warning = null;

        var options = WatchlistOptions.From(config, message => warning = message);

        Assert.Equal(CompletionMode.CaughtUp, options.Mode);
        Assert.Null(warning);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    [InlineData("99")]
    [InlineData("-1")]
    public void From_NumericCompletionMode_FallsBackToDefault(string mode)
    {
        var config = new PluginConfiguration { CompletionMode = mode };

        var options = WatchlistOptions.From(config);

        Assert.Equal(CompletionMode.EndedAndFullyWatched, options.Mode);
    }

    [Fact]
    public void From_NormalizesNullExemptTag()
    {
        var config = new PluginConfiguration { ExemptTag = null! };

        var options = WatchlistOptions.From(config);

        Assert.Equal(string.Empty, options.ExemptTag);
    }

    [Fact]
    public void From_DefaultsWaitForAiringToTrue()
    {
        var options = WatchlistOptions.From(new PluginConfiguration());

        Assert.True(options.WaitForAiring);
    }

    [Fact]
    public void Signature_IgnoresRemovalPolicyToggles()
    {
        var first = WatchlistOptions.From(new PluginConfiguration());
        var second = WatchlistOptions.From(new PluginConfiguration
        {
            WaitForAiring = false,
            EnableRewatch = false,
            AutoRemoveSeasons = false
        });

        Assert.Equal(first.Signature, second.Signature);
    }

    [Fact]
    public void From_DefaultsRemoveSeasonsWhenSeriesFavoritedToTrue()
    {
        var config = new PluginConfiguration();

        var options = WatchlistOptions.From(config);

        Assert.True(config.RemoveSeasonsWhenSeriesFavorited);
        Assert.True(options.RemoveSeasonsWhenSeriesFavorited);
    }

    [Fact]
    public void From_MapsRemoveSeasonsWhenSeriesFavorited()
    {
        var options = WatchlistOptions.From(new PluginConfiguration
        {
            RemoveSeasonsWhenSeriesFavorited = false
        });

        Assert.False(options.RemoveSeasonsWhenSeriesFavorited);
    }

    [Fact]
    public void Signature_IgnoresRemoveSeasonsWhenSeriesFavorited()
    {
        var first = WatchlistOptions.From(new PluginConfiguration());
        var second = WatchlistOptions.From(new PluginConfiguration
        {
            RemoveSeasonsWhenSeriesFavorited = false
        });

        Assert.Equal(first.Signature, second.Signature);
    }

    [Fact]
    public void Signature_ChangesWithCompletionAffectingOptions()
    {
        var first = WatchlistOptions.From(new PluginConfiguration());
        var second = WatchlistOptions.From(new PluginConfiguration
        {
            CompletionMode = "CaughtUp"
        });

        Assert.NotEqual(first.Signature, second.Signature);
    }

    [Fact]
    public void Signature_ChangesWhenSpecialHandlingChanges()
    {
        var first = WatchlistOptions.From(new PluginConfiguration());
        var second = WatchlistOptions.From(new PluginConfiguration
        {
            ExcludeSpecials = false
        });

        Assert.NotEqual(first.Signature, second.Signature);
    }

    [Fact]
    public void Signature_ChangesWhenUnknownStatusHandlingChanges()
    {
        var first = WatchlistOptions.From(new PluginConfiguration());
        var second = WatchlistOptions.From(new PluginConfiguration
        {
            TreatUnknownSeriesStatusAsEnded = true
        });

        Assert.NotEqual(first.Signature, second.Signature);
    }

    [Theory]
    [InlineData("caughtup", CompletionMode.CaughtUp)]
    [InlineData("LATESTSEASONWATCHED", CompletionMode.LatestSeasonWatched)]
    [InlineData("endedandfullywatched", CompletionMode.EndedAndFullyWatched)]
    public void From_ParsesCompletionModeCaseInsensitively(string mode, CompletionMode expected)
    {
        var config = new PluginConfiguration { CompletionMode = mode };

        var options = WatchlistOptions.From(config);

        Assert.Equal(expected, options.Mode);
    }

    [Fact]
    public void From_InvalidCompletionMode_SanitizesNewlinesInWarning()
    {
        var config = new PluginConfiguration { CompletionMode = "Bad\nMode\rX" };
        string? warning = null;

        var options = WatchlistOptions.From(config, message => warning = message);

        Assert.Equal(CompletionMode.EndedAndFullyWatched, options.Mode);
        Assert.NotNull(warning);
        Assert.DoesNotContain("\n", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void From_TrimsExemptTag()
    {
        var config = new PluginConfiguration { ExemptTag = "  keep-favorite  " };

        var options = WatchlistOptions.From(config);

        Assert.Equal("keep-favorite", options.ExemptTag);
    }
}
