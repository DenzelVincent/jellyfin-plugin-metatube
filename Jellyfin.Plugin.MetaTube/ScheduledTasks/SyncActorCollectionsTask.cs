#if !__EMBY__
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MetaTube.Extensions;
using Jellyfin.Plugin.MetaTube.Helpers;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MetaTube.ScheduledTasks;

/// <summary>
/// 演员合集的全库同步任务：每日兜底（默认 4:00，与整理元数据的 3:00 错开），也可手动运行。
/// 单片元数据刷新后的增量同步由 CollectionWatcher 走同一个 ActorCollectionUpdater；
/// 两边共用 ActorCollectionLock，重建期间增量请求排队等待。
///
/// 增量对齐而非全删重建：合集按 person:&lt;guid&gt; pid 命中，用户改过的合集名与手工成员都会保留。
/// </summary>
public class SyncActorCollectionsTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly ICollectionManager _collectionManager;
    private readonly IProviderManager _providerManager;
    private readonly ILogger _logger;

    public SyncActorCollectionsTask(ILogger<SyncActorCollectionsTask> logger, ILibraryManager libraryManager,
        ICollectionManager collectionManager, IProviderManager providerManager)
    {
        _logger = logger;
        _libraryManager = libraryManager;
        _collectionManager = collectionManager;
        _providerManager = providerManager;
    }

    public string Key => $"{Plugin.ProviderName}SyncActorCollections";

    public string Name => "同步演员合集";

    public string Description =>
        $"按 {Plugin.ProviderName} 影片的演职人员全量对齐演员合集：以 Jellyfin 的演员条目为身份，创建或补充缺失成员，" +
        "移除范围只限本插件刮削的影片，不删除合集。";

    public string Category => Plugin.ProviderName;

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(4).Ticks
        };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await Task.Yield();

        var config = Plugin.Instance.Configuration;
        if (!config.EnableActorCollections)
        {
            _logger.Info("Actor collections disabled, nothing to do");
            progress?.Report(100);
            return;
        }

        var minMovieCount = config.ActorCollectionMinMovieCount;
        if (minMovieCount < 1)
        {
            _logger.Warn("Invalid actor collection minimum movie count: {0}, fallback to 1", minMovieCount);
            minMovieCount = 1;
        }

        var libraryScope = ActorCollectionScope.ParseLibraryIds(config.ActorCollectionLibraryIds);

        progress?.Report(0);

        // 只处理本插件刮出来的影片；历史数据 provider key 有 "MetaTube"/"metatube" 两种写法，两种都要带上。
        var movieQuery = new InternalItemsQuery
        {
            MediaTypes = new[] { MediaType.Video },
            IncludeItemTypes = new[] { BaseItemKind.Movie },
            HasAnyProviderId = ActorCollectionExtensions.BuildMetaTubeProviderFilter()
        };

        List<BaseItem> movies;
        HashSet<Guid> allMetaTubeIds;
        if (libraryScope.Length == 0)
        {
            movies = _libraryManager.GetItemList(movieQuery).ToList();
            allMetaTubeIds = movies.Select(movie => movie.Id).ToHashSet();
        }
        else
        {
            // 范围外的影片不参与分组，但必须留在移除作用域里：
            // 把某个库从白名单摘掉后，它的旧成员要靠这次扫描才删得掉。
            allMetaTubeIds = _libraryManager.GetItemIds(movieQuery).ToHashSet();
            movieQuery.AncestorIds = libraryScope;
            movies = _libraryManager.GetItemList(movieQuery).ToList();
        }

        var inScopeIds = movies.Select(movie => movie.Id).ToHashSet();
        if (libraryScope.Length > 0)
            _logger.Info("Actor collection library scope: {0} library(ies), {1} movie(s) in scope, {2} out of scope",
                libraryScope.Length, inScopeIds.Count, allMetaTubeIds.Count - inScopeIds.Count);

        using var collectionLock = await ActorCollectionLock.AcquireAsync(cancellationToken)
            .ConfigureAwait(false);

        var refs = new List<ActorCollectionSync.ActorRef>();
        var noActorIds = new List<Guid>();
        var withActorIds = new List<Guid>();
        var multiActorIds = new List<Guid>();
        foreach (var (movieIndex, movie) in movies.WithIndex())
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((double)movieIndex / Math.Max(movies.Count, 1) * 15);

            var actors = _libraryManager.GetActors(movie);
            var actorKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var actor in actors)
            {
                if (string.IsNullOrWhiteSpace(actor.Name))
                    continue;

                var personId = ResolvePersonId(actor);
                actorKeys.Add(ActorCollectionSync.BuildGroupKey(personId, actor.Name));
            }

            if (actorKeys.Count == 0)
            {
                noActorIds.Add(movie.Id);
                continue;
            }

            withActorIds.Add(movie.Id);

            // 多人共演只进专门合集，不再进入普通演员合集；移除范围仍包含它，旧成员会被清出。
            if (config.EnableMultiActorCollection && ActorCollectionSync.IsMultiActor(actorKeys.Count))
            {
                multiActorIds.Add(movie.Id);
                continue;
            }

            refs.AddRange(actors
                .Where(actor => !string.IsNullOrWhiteSpace(actor.Name))
                .Select(actor => new ActorCollectionSync.ActorRef(movie.Id, ResolvePersonId(actor), actor.Name)));
        }

        // 无演员合集的移除作用域：本批有演员的影片 + 白名单外的影片；
        // 手工加入的非 MetaTube 条目仍不在作用域内。
        var noActorRemoveScope = new HashSet<Guid>(withActorIds);
        if (libraryScope.Length > 0)
            noActorRemoveScope.UnionWith(allMetaTubeIds.Where(id => !inScopeIds.Contains(id)));

        var groups = ActorCollectionSync.Build(refs);

        // 合集名以 Person 实体当前名字为准：演员页手动改名后，下一轮就建出新合集名。
        // 已有合集不因改名而重建——身份由 person: pid 保证。
        foreach (var group in groups.Values.Where(group => group.PersonId != Guid.Empty))
        {
            if (_libraryManager.GetItemById(group.PersonId) is Person person &&
                !string.IsNullOrWhiteSpace(person.Name))
                group.DisplayName = person.Name.Trim();
        }

        var collections = _libraryManager.ReadCollections();
        var index = new ActorCollectionSync.Index(collections);
        var updater = new ActorCollectionUpdater(_libraryManager, _collectionManager, _providerManager, _logger);

        var created = 0;
        var updated = 0;
        var unchanged = 0;
        foreach (var (itemIndex, group) in groups.Values.WithIndex())
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(15 + (double)itemIndex / Math.Max(groups.Count, 1) * 70);

            try
            {
                // 成员按演职表取全量：本次扫描只覆盖带 MetaTube pid 的影片，按它算成员会漏片。
                var credited = _libraryManager.GetActorMovieIds(group.CreditNames, libraryScope);
                if (credited.Count > 0)
                    group.MovieIds.UnionWith(credited);

                var action = await updater.SyncGroupAsync(group, index, allMetaTubeIds, minMovieCount,
                    cancellationToken).ConfigureAwait(false);
                switch (action)
                {
                    case ActorCollectionSync.SyncAction.Create:
                        created++;
                        break;
                    case ActorCollectionSync.SyncAction.Update:
                        updated++;
                        break;
                    default:
                        unchanged++;
                        break;
                }
            }
            catch (Exception e)
            {
                // 单个演员失败只记日志并继续，与上游整理任务同口径。
                _logger.Error("Sync actor collection error: {0} ({1})", group.DisplayName, e.Message);
            }
        }

        if (config.EnableNoActorCollection)
        {
            try
            {
                await NoActorCollectionSync.SyncAsync(_libraryManager, _collectionManager, noActorIds,
                    noActorRemoveScope, collections, _logger, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.Error("Sync no-actor collection error: {0}", e.Message);
            }
        }

        if (config.EnableMultiActorCollection)
        {
            try
            {
                await MultiActorCollectionSync.SyncAsync(_libraryManager, _collectionManager, multiActorIds,
                    allMetaTubeIds, collections, _logger, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.Error("Sync multi-actor collection error: {0}", e.Message);
            }
        }

        progress?.Report(95);

        // 兜住「停机期间删了影片」：即时清理由 CollectionWatcher 的事件监听负责。
        var removed = EmptyCollectionCleaner.RemoveAll(_libraryManager, _logger);
        if (removed > 0)
            _logger.Info("Removed {0} empty collection(s)", removed);

        _logger.Info("Actor collections synced: {0} created, {1} updated, {2} unchanged",
            created, updated, unchanged);

        progress?.Report(100);
    }

    private Guid ResolvePersonId(PersonInfo actor)
    {
        if (actor.Id == Guid.Empty)
            return Guid.Empty;

        return _libraryManager.GetItemById(actor.Id) is Person ? actor.Id : Guid.Empty;
    }
}
#endif