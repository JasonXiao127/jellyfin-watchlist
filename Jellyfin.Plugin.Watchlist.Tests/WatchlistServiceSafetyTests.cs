using System.Reflection;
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
/// Service-level safety tests for the audit fixes. Plugin.Instance is static,
/// so these tests run sequentially within the class and reset it afterwards.
/// </summary>
public sealed class WatchlistServiceSafetyTests : IDisposable
{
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

        BaseItem.LibraryManager = harness.LibraryManager;
        var method = typeof(WatchlistService).GetMethod(
            "GetSeriesAiring",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var options = WatchlistOptions.From(new PluginConfiguration());

        var airing = (AiringInfo)method.Invoke(harness.Service, [harness.User, series, options])!;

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

        var method = typeof(WatchlistService).GetMethod(
            "ClearFolderPlayedState",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        method.Invoke(harness.Service, [harness.User, movie]);

        Assert.False(fullSnapshotSaved);
        Assert.NotNull(savedDto);
        Assert.False(savedDto.Played);
        Assert.Equal(0, savedDto.PlayCount);
        Assert.Equal(0, savedDto.PlaybackPositionTicks);
        Assert.Null(savedDto.IsFavorite);
        Assert.Null(savedDto.Rating);
        Assert.Null(savedDto.LastPlayedDate);
    }

    public void Dispose()
    {
        ResetPluginInstance();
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
        Action<UserItemData?, UpdateUserItemDataDto?>? onSaveUserData = null)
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

        var pluginXml = Proxy<IXmlSerializer>.Create((_, _) => null);
        var pluginPaths = Proxy<IApplicationPaths>.Create((method, _) =>
            method.ReturnType == typeof(string)
                ? Path.Combine(_root, "plugin-config")
                : DefaultValue(method.ReturnType));
        var plugin = new Plugin(pluginPaths, pluginXml);
        SetPluginConfiguration(plugin, config);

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

                    if (query.ItemIds is { Length: > 0 })
                    {
                        return favoriteLookupReturnsEmpty ? [] : favorites;
                    }

                    return favorites;
                case "GetItemById":
                    var id = (Guid)args![0]!;
                    return favorites.FirstOrDefault(item => item.Id == id);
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
                    return new[] { user };
                case "GetUserById":
                    return user;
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
                    var items = ((IReadOnlyList<BaseItem>)args![0]!).Select(item => item.Id).ToList();
                    return onUserDataBatch?.Invoke(items)
                        ?? items.ToDictionary(id => id, _ => new UserItemData { Key = "0" });
                case "SaveUserData":
                    onSave();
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

    private static object? DefaultValue(Type? type)
    {
        if (type is null || type == typeof(void))
        {
            return null;
        }

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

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
