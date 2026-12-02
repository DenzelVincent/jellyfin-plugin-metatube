#if !__EMBY__
using Jellyfin.Plugin.MetaTube.Extensions;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MetaTube.Helpers;

/// <summary>
/// 演员合集逐组写入：按 Person 身份匹配现有合集、算差集、建/补合集、对齐封面与片数。
/// 每日全库任务与 CollectionWatcher 的增量同步共用这一份，保证两条入口的阈值、
/// 身份回写与「手工条目不动」口径一致。这里不做跨源演员搜索（V3 已取消）。
/// </summary>
public sealed class ActorCollectionUpdater
{
    private readonly ILibraryManager _libraryManager;
    private readonly ICollectionManager _collectionManager;
    private readonly IProviderManager _providerManager;
    private readonly ILogger _logger;

    public ActorCollectionUpdater(ILibraryManager libraryManager, ICollectionManager collectionManager,
        IProviderManager providerManager, ILogger logger)
    {
        _libraryManager = libraryManager;
        _collectionManager = collectionManager;
        _providerManager = providerManager;
        _logger = logger;
    }

    public async Task<ActorCollectionSync.SyncAction> SyncGroupAsync(ActorCollectionSync.ActorGroup group,
        ActorCollectionSync.Index index, IReadOnlySet<Guid> scannedIds, int minMovieCount,
        CancellationToken cancellationToken)
    {
        var existing = index.Find(group, out var nameConflict);

        // 同名但属于另一个 Person：不接管，按新建处理。记 Warn 便于发现重名演员。
        if (nameConflict)
            _logger.Warn("Actor collection name conflict: {0} belongs to another person, create a new collection",
                group.DisplayName);

        var plan = ActorCollectionSync.Plan(group, existing, scannedIds, minMovieCount);
        if (!string.IsNullOrWhiteSpace(plan.SkipReason))
            _logger.Debug("Skip creating actor collection: {0}", plan.SkipReason);

        if (plan.Action == ActorCollectionSync.SyncAction.Create)
        {
            var box = await _collectionManager.CreateCollectionAsync(new CollectionCreationOptions
            {
                Name = plan.Name,
                ItemIdList = plan.AddItemIds.Select(id => id.ToString()).ToList(),
                ProviderIds = BuildProviderIds(plan)
            }).ConfigureAwait(false);

            _logger.Info("Create actor collection: {0} ({1} movies)", plan.Name, plan.AddItemIds.Count);

            // 不把服务端对 ItemIdList 的处理当唯一依据：成员数对不上就补一次，本身幂等。
            var children = box.LinkedChildren ?? Array.Empty<LinkedChild>();
            var missing = plan.AddItemIds.Where(id => !children.Any(child => child.ItemId == id)).ToList();
            if (missing.Count > 0)
                await _collectionManager.AddToCollectionAsync(box.Id, missing).ConfigureAwait(false);

            await AlignCoverAsync(box, group, cancellationToken).ConfigureAwait(false);
            await _libraryManager.SyncCollectionCountRatingAsync(box.Id, _logger, cancellationToken)
                .ConfigureAwait(false);
            return plan.Action;
        }

        if (plan.CollectionId is { } collectionId)
        {
            if (plan.AddItemIds.Count > 0)
            {
                await _collectionManager.AddToCollectionAsync(collectionId, plan.AddItemIds).ConfigureAwait(false);
                _logger.Info("Add {0} movie(s) to actor collection: {1}", plan.AddItemIds.Count, plan.Name);
            }

            if (plan.RemoveItemIds.Count > 0)
            {
                await _collectionManager.RemoveFromCollectionAsync(collectionId, plan.RemoveItemIds)
                    .ConfigureAwait(false);
                _logger.Info("Remove {0} movie(s) from actor collection: {1}", plan.RemoveItemIds.Count, plan.Name);
            }

            // pid 写在成员对齐之后：写 pid 需要读整份合集再回写，排在前面会有覆盖刚改完成员的风险。
            if (plan.NeedsOwnPid)
                await _libraryManager.EnsureCollectionPidAsync(collectionId, plan.PersonId, _logger,
                    cancellationToken).ConfigureAwait(false);

            if (_libraryManager.GetItemById(collectionId) is BoxSet collection)
                await AlignCoverAsync(collection, group, cancellationToken).ConfigureAwait(false);

            await _libraryManager.SyncCollectionCountRatingAsync(collectionId, _logger, cancellationToken)
                .ConfigureAwait(false);
        }

        return plan.Action;
    }

    private static Dictionary<string, string> BuildProviderIds(ActorCollectionSync.SyncPlan plan)
    {
        var providerIds = new Dictionary<string, string>();
        if (plan.PersonId != Guid.Empty)
            providerIds[Plugin.ProviderId] = ActorCollectionSync.EncodePersonPid(plan.PersonId);
        return providerIds;
    }

    /// <summary>封面以 Person 实体当前主图为准；Person 没有本地图时才用其 MetaTube 演员 pid 回落相册。</summary>
    private async Task AlignCoverAsync(BoxSet collection, ActorCollectionSync.ActorGroup group,
        CancellationToken cancellationToken)
    {
        var person = group.PersonId != Guid.Empty
            ? _libraryManager.GetItemById(group.PersonId) as Person
            : null;
        person ??= _libraryManager.GetPerson(group.DisplayName);

        var provider = string.Empty;
        var actorId = string.Empty;
        var pid = person?.GetPid(Plugin.ProviderId);
        if (pid is not null && !string.IsNullOrEmpty(pid.Provider) && !string.IsNullOrEmpty(pid.Id) &&
            ActorCollectionSync.ParsePersonPid(pid) == Guid.Empty)
        {
            provider = pid.Provider;
            actorId = pid.Id;
        }

        await CollectionCoverSync.AlignAsync(collection, person, provider, actorId, _libraryManager,
            _providerManager, _logger, cancellationToken).ConfigureAwait(false);
    }
}
#endif