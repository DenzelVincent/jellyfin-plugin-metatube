#if !__EMBY__
using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MetaTube.Extensions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MetaTube.Helpers;

/// <summary>
/// 跟着媒体库变化即时维护演员合集：
///
/// ① 影片删除 → 去抖后清理没有任何存活成员的合集；
/// ② 演员条目换图 → 把该演员合集的封面对齐过去；
/// ③ 影片元数据刷新落库 → 去抖后按该批影片涉及的 Person 做一次增量同步。
///
/// 三件事都去抖：删除成批发生，换图与整库刷新也会连续触发多次条目更新。
/// 合集/演员的写入自身会再触发 ItemUpdated，但这里影片只认元数据类型、演员只认换图，不会自循环。
/// </summary>
public sealed class CollectionWatcher : IHostedService
{
    private static readonly TimeSpan RemovalDebounce = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan CoverDebounce = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan CoverInterval = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan MovieSyncDebounce = TimeSpan.FromSeconds(5);

    /// <summary>会改变演职表的落库类型。纯图片更新不会换演员，不触发合集同步。</summary>
    private const ItemUpdateType MovieSyncReasons =
        ItemUpdateType.MetadataImport | ItemUpdateType.MetadataDownload | ItemUpdateType.MetadataEdit;

    private readonly ILibraryManager _libraryManager;
    private readonly ICollectionManager _collectionManager;
    private readonly IProviderManager _providerManager;
    private readonly ILogger<CollectionWatcher> _logger;

    private readonly ConcurrentDictionary<Guid, DateTime> _pendingCovers = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _pendingMovies = new();

    private int _cleanupRequested;
    private int _cleanupActive;
    private int _coverActive;
    private int _movieSyncActive;

    public CollectionWatcher(ILibraryManager libraryManager, ICollectionManager collectionManager,
        IProviderManager providerManager, ILogger<CollectionWatcher> logger)
    {
        _libraryManager = libraryManager;
        _collectionManager = collectionManager;
        _providerManager = providerManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved -= OnItemRemoved;
        _libraryManager.ItemRemoved += OnItemRemoved;
        _libraryManager.ItemUpdated -= OnItemUpdated;
        _libraryManager.ItemUpdated += OnItemUpdated;
        _logger.LogInformation("Collection watcher started");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved -= OnItemRemoved;
        _libraryManager.ItemUpdated -= OnItemUpdated;
        return Task.CompletedTask;
    }

    private void OnItemRemoved(object sender, ItemChangeEventArgs e)
    {
        if (e?.Item is not Movie)
            return;

        RequestCleanup();
    }

    private void RequestCleanup()
    {
        Interlocked.Exchange(ref _cleanupRequested, 1);
        if (Interlocked.CompareExchange(ref _cleanupActive, 1, 0) != 0)
            return;

        _ = Task.Run(CleanupWorkerAsync);
    }

    private async Task CleanupWorkerAsync()
    {
        try
        {
            do
            {
                await Task.Delay(RemovalDebounce).ConfigureAwait(false);
            }
            while (Interlocked.Exchange(ref _cleanupRequested, 0) == 1);

            var removed = EmptyCollectionCleaner.RemoveAll(_libraryManager, _logger);
            if (removed > 0)
                _logger.LogInformation("Removed {0} empty collection(s) after item removal", removed);
        }
        catch (Exception e)
        {
            _logger.LogWarning("Remove empty collections failed: {0}", e.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _cleanupActive, 0);
            if (Volatile.Read(ref _cleanupRequested) == 1)
                RequestCleanup();
        }
    }

    private void OnItemUpdated(object sender, ItemChangeEventArgs e)
    {
        if (e?.Item is Person person)
        {
            if ((e.UpdateReason & ItemUpdateType.ImageUpdate) == 0)
                return;

            _pendingCovers[person.Id] = DateTime.UtcNow;
            StartCoverWorker();
            return;
        }

        if (e?.Item is not Movie movie)
            return;

        if ((e.UpdateReason & MovieSyncReasons) == 0)
            return;

        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.EnableActorCollections)
            return;

        if (!movie.HasMetaTubePid())
            return;

        _pendingMovies[movie.Id] = DateTime.UtcNow;
        StartMovieWorker();
    }

    private void StartCoverWorker()
    {
        if (Interlocked.CompareExchange(ref _coverActive, 1, 0) != 0)
            return;

        _ = Task.Run(CoverWorkerAsync);
    }

    private async Task CoverWorkerAsync()
    {
        try
        {
            while (true)
            {
                var target = Guid.Empty;
                var earliest = DateTime.MaxValue;
                foreach (var (id, at) in _pendingCovers)
                {
                    if (at < earliest)
                    {
                        earliest = at;
                        target = id;
                    }
                }

                if (target == Guid.Empty)
                    break;

                var wait = CoverDebounce - (DateTime.UtcNow - earliest);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait)
                        .ConfigureAwait(false);
                    continue;
                }

                _pendingCovers.TryRemove(target, out _);
                try
                {
                    await AlignPersonCollectionsAsync(target).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _logger.LogWarning("Align collection cover after actor image change failed: {0}", e.Message);
                }

                await Task.Delay(CoverInterval).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _coverActive, 0);
            if (!_pendingCovers.IsEmpty)
                StartCoverWorker();
        }
    }

    private void StartMovieWorker()
    {
        if (Interlocked.CompareExchange(ref _movieSyncActive, 1, 0) != 0)
            return;

        _ = Task.Run(MovieSyncWorkerAsync);
    }

    private async Task MovieSyncWorkerAsync()
    {
        try
        {
            while (true)
            {
                var latest = DateTime.MinValue;
                foreach (var at in _pendingMovies.Values)
                {
                    if (at > latest)
                        latest = at;
                }

                if (latest == DateTime.MinValue)
                    break;

                // 整库刷新期间事件会连续到来：安静下来才一次性处理，避免每部片各扫一遍合集。
                var wait = MovieSyncDebounce - (DateTime.UtcNow - latest);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait)
                        .ConfigureAwait(false);
                    continue;
                }

                var movieIds = _pendingMovies.Keys.ToList();
                foreach (var id in movieIds)
                    _pendingMovies.TryRemove(id, out _);

                try
                {
                    await SyncMovieCollectionsAsync(movieIds).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _logger.LogWarning("Sync actor collections after movie update failed: {0}", e.Message);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _movieSyncActive, 0);
            if (!_pendingMovies.IsEmpty)
                StartMovieWorker();
        }
    }

    /// <summary>
    /// 只处理这一批影片涉及的 Person：成员仍按演职表取全量（与每日任务同口径），
    /// 但移除范围只限这一批影片，用户手工塞进合集的其它条目不会被误删。
    /// </summary>
    private async Task SyncMovieCollectionsAsync(IReadOnlyCollection<Guid> movieIds)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.EnableActorCollections)
            return;

        using var collectionLock = await ActorCollectionLock.AcquireAsync(CancellationToken.None)
            .ConfigureAwait(false);

        var minMovieCount = Math.Max(config.ActorCollectionMinMovieCount, 1);
        var libraryScope = ActorCollectionScope.ParseLibraryIds(config.ActorCollectionLibraryIds);

        var refs = new List<ActorCollectionSync.ActorRef>();
        var scopedIds = new HashSet<Guid>();
        var noActorIds = new List<Guid>();
        var withActorIds = new List<Guid>();
        var multiActorIds = new List<Guid>();
        foreach (var movieId in movieIds)
        {
            if (_libraryManager.GetItemById(movieId) is not Movie movie)
                continue;

            if (!movie.HasMetaTubePid())
                continue;

            if (!_libraryManager.IsInActorCollectionScope(movie, libraryScope))
                continue;

            scopedIds.Add(movie.Id);
            var actors = _libraryManager.GetActors(movie);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var actor in actors)
            {
                var personId = ResolvePersonId(actor);
                if (!string.IsNullOrWhiteSpace(actor.Name))
                    keys.Add(ActorCollectionSync.BuildGroupKey(personId, actor.Name));
            }

            if (keys.Count == 0)
            {
                noActorIds.Add(movie.Id);
                continue;
            }

            withActorIds.Add(movie.Id);
            if (config.EnableMultiActorCollection && ActorCollectionSync.IsMultiActor(keys.Count))
            {
                multiActorIds.Add(movie.Id);
                continue;
            }

            refs.AddRange(actors
                .Where(actor => !string.IsNullOrWhiteSpace(actor.Name))
                .Select(actor => new ActorCollectionSync.ActorRef(movie.Id, ResolvePersonId(actor), actor.Name)));
        }

        if (scopedIds.Count == 0)
            return;

        var collections = _libraryManager.ReadCollections();

        if (config.EnableNoActorCollection)
        {
            try
            {
                await NoActorCollectionSync.SyncAsync(_libraryManager, _collectionManager, noActorIds, withActorIds,
                    collections, _logger, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogWarning("Sync no-actor collection after movie update failed: {0}", e.Message);
            }
        }

        if (config.EnableMultiActorCollection)
        {
            try
            {
                await MultiActorCollectionSync.SyncAsync(_libraryManager, _collectionManager, multiActorIds, scopedIds,
                    collections, _logger, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogWarning("Sync multi-actor collection after movie update failed: {0}", e.Message);
            }
        }

        var groups = ActorCollectionSync.Build(refs);
        if (groups.Count == 0)
            return;

        var index = new ActorCollectionSync.Index(collections);
        var updater = new ActorCollectionUpdater(_libraryManager, _collectionManager, _providerManager, _logger);

        var created = 0;
        var updated = 0;
        foreach (var group in groups.Values)
        {
            try
            {
                var credited = _libraryManager.GetActorMovieIds(group.CreditNames, libraryScope);
                if (credited.Count > 0)
                    group.MovieIds.UnionWith(credited);

                var action = await updater.SyncGroupAsync(group, index, scopedIds, minMovieCount,
                    CancellationToken.None).ConfigureAwait(false);
                if (action == ActorCollectionSync.SyncAction.Create)
                    created++;
                else if (action == ActorCollectionSync.SyncAction.Update)
                    updated++;
            }
            catch (Exception e)
            {
                _logger.LogWarning("Sync actor collection after movie update failed: {0} ({1})",
                    group.DisplayName, e.Message);
            }
        }

        if (created > 0 || updated > 0)
        {
            _logger.LogInformation(
                "Actor collections synced after movie update: {0} created, {1} updated ({2} movie(s))",
                created, updated, scopedIds.Count);
        }
    }

    private Guid ResolvePersonId(PersonInfo actor)
    {
        if (actor.Id == Guid.Empty)
            return Guid.Empty;

        return _libraryManager.GetItemById(actor.Id) is Person ? actor.Id : Guid.Empty;
    }

    private async Task AlignPersonCollectionsAsync(Guid personId)
    {
        if (_libraryManager.GetItemById(personId) is not Person person)
            return;

        var personPid = person.GetPid(Plugin.ProviderId);
        var provider = string.Empty;
        var actorId = string.Empty;
        if (!string.IsNullOrEmpty(personPid.Provider) && !string.IsNullOrEmpty(personPid.Id) &&
            ActorCollectionSync.ParsePersonPid(personPid) == Guid.Empty)
        {
            provider = personPid.Provider;
            actorId = personPid.Id;
        }

        var boxes = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.BoxSet }
        }).OfType<BoxSet>().ToList();

        foreach (var box in boxes)
        {
            var pid = box.GetPid(Plugin.ProviderId);
            var collectionPersonId = ActorCollectionSync.ParsePersonPid(pid);
            var matches = collectionPersonId != Guid.Empty
                ? collectionPersonId == person.Id
                : ActorCollectionSync.IsSameName(box.Name, person.Name);

            if (!matches)
                continue;

            await CollectionCoverSync.AlignAsync(box, person, provider, actorId, _libraryManager, _providerManager,
                _logger, CancellationToken.None).ConfigureAwait(false);
        }
    }
}

public sealed class CollectionWatcherServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<IHostedService, CollectionWatcher>();
    }
}
#endif