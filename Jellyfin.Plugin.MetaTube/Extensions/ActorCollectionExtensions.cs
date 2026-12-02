#if !__EMBY__
#pragma warning disable CA2254

using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MetaTube.Helpers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MetaTube.Extensions;

/// <summary>
/// 演员合集用到的服务端查询与写入。与上游 JellyfinExtensions 分开成新文件，上游同步时不冲突。
/// </summary>
public static class ActorCollectionExtensions
{
    /// <summary>
    /// 影片是否带 MetaTube pid。历史数据 provider key 有 "MetaTube"/"metatube" 两种写法，
    /// 内存 ProviderIds 不区分大小写，所以统一按内存口径判断。
    /// </summary>
    public static bool HasMetaTubePid(this BaseItem item)
    {
        var pid = item.GetPid(Plugin.ProviderId);
        return !string.IsNullOrEmpty(pid.Provider) && !string.IsNullOrEmpty(pid.Id);
    }

    /// <summary>数据库筛片用的 provider 过滤，必须同时带上两种历史写法。</summary>
    public static Dictionary<string, string> BuildMetaTubeProviderFilter()
    {
        return new Dictionary<string, string>
        {
            { Plugin.ProviderId, string.Empty },
            { Plugin.ProviderId.ToLowerInvariant(), string.Empty }
        };
    }

    /// <summary>取影片演职表里的演员行（含 PersonInfo.Id，可用于按 Person 实体归组）。</summary>
    public static IReadOnlyList<PersonInfo> GetActors(this ILibraryManager manager, BaseItem item)
    {
        return manager.GetPeople(item).Where(person => person.Type == PersonKind.Actor).ToList();
    }

    /// <summary>
    /// 「这位演员参演了哪些影片」：按演职名原样反查，与服务端演员详情页同一口径。
    /// 不能用 PersonIds：它要求 Person 条目按演职名可联表，条目缺失时会静默返回空集。
    /// 白名单非空时把范围下推给数据库，避免范围外的同名演员影片被重新加回合集。
    /// </summary>
    public static HashSet<Guid> GetActorMovieIds(this ILibraryManager manager, IEnumerable<string> creditNames,
        IReadOnlyCollection<Guid> libraryScope = null)
    {
        var scope = libraryScope is { Count: > 0 } ? libraryScope.ToArray() : null;
        var ids = new HashSet<Guid>();
        foreach (var name in creditNames.Where(name => !string.IsNullOrEmpty(name)))
        {
            var query = new InternalItemsQuery
            {
                Person = name,
                MediaTypes = new[] { MediaType.Video },
                IncludeItemTypes = new[] { BaseItemKind.Movie }
            };
            if (scope is not null)
                query.AncestorIds = scope;

            foreach (var item in manager.GetItemList(query))
                ids.Add(item.Id);
        }

        return ids;
    }

    /// <summary>影片是否落在媒体库白名单内；空范围表示全部库。</summary>
    public static bool IsInActorCollectionScope(this ILibraryManager manager, BaseItem item,
        IReadOnlyCollection<Guid> libraryScope)
    {
        if (libraryScope is null || libraryScope.Count == 0)
            return true;

        return ActorCollectionScope.Includes(libraryScope,
            manager.GetCollectionFolders(item).Select(folder => folder.Id));
    }

    /// <summary>
    /// 一次查询拿全部 BoxSet，折算成 ActorCollectionSync 用的轻量记录。
    /// 不按 pid 过滤：用户手建的同名合集也要被查到才能复用。
    /// </summary>
    public static List<ActorCollectionSync.ExistingCollection> ReadCollections(this ILibraryManager manager)
    {
        var result = new List<ActorCollectionSync.ExistingCollection>();
        foreach (var box in manager.GetItemList(new InternalItemsQuery
                 {
                     IncludeItemTypes = new[] { BaseItemKind.BoxSet }
                 }).OfType<BoxSet>())
        {
            var pid = box.GetPid(Plugin.ProviderId);
            result.Add(new ActorCollectionSync.ExistingCollection
            {
                Id = box.Id,
                Name = box.Name,
                PersonId = ActorCollectionSync.ParsePersonPid(pid),
                MemberIds = new HashSet<Guid>((box.LinkedChildren ?? Array.Empty<LinkedChild>())
                    .Where(child => child.ItemId.HasValue)
                    .Select(child => child.ItemId.Value))
            });
        }

        return result;
    }

    /// <summary>给复用/新建的合集补写 person:&lt;guid&gt; pid，落库类型与上游整理任务一致。</summary>
    public static async Task EnsureCollectionPidAsync(this ILibraryManager manager, Guid collectionId, Guid personId,
        ILogger logger, CancellationToken cancellationToken)
    {
        if (personId == Guid.Empty)
            return;

        if (manager.GetItemById(collectionId) is not BaseItem item)
        {
            logger.Warn("Collection not found when writing pid: {0}", collectionId);
            return;
        }

        var pid = ActorCollectionSync.EncodePersonPid(personId);
        if (item.ProviderIds.TryGetValue(Plugin.ProviderId, out var current) &&
            string.Equals(current, pid, StringComparison.Ordinal))
            return;

        item.ProviderIds[Plugin.ProviderId] = pid;
        await manager.UpdateItemAsync(item, item, ItemUpdateType.MetadataEdit, cancellationToken)
            .ConfigureAwait(false);
        logger.Info("Write person pid to collection: {0} [{1}]", item.Name, pid);
    }

    /// <summary>合集内存活成员数：LinkedChildren 的外键是 NoAction，影片删除后链接不会消失。</summary>
    public static int CountLivingMembers(this ILibraryManager manager, BoxSet box)
    {
        var ids = (box.LinkedChildren ?? Array.Empty<LinkedChild>())
            .Where(child => child.ItemId.HasValue)
            .Select(child => child.ItemId.Value)
            .Distinct()
            .ToArray();

        return ids.Length == 0 ? 0 : manager.GetItemList(new InternalItemsQuery { ItemIds = ids }).Count;
    }

    public static bool NeedsCountRatingWrite(float? current, float? target)
    {
        return current != target;
    }

    /// <summary>按开关把存活片数写进 CommunityRating，关闭时清成 null；值没变不落库。</summary>
    public static async Task SyncCollectionCountRatingAsync(this ILibraryManager manager, Guid collectionId,
        ILogger logger, CancellationToken cancellationToken)
    {
        if (manager.GetItemById(collectionId) is not BoxSet box)
            return;

        float? target = null;
        if (Plugin.Instance.Configuration.EnableCollectionCountRating)
            target = manager.CountLivingMembers(box);

        if (!NeedsCountRatingWrite(box.CommunityRating, target))
            return;

        box.CommunityRating = target;
        await manager.UpdateItemAsync(box, box, ItemUpdateType.MetadataEdit, cancellationToken)
            .ConfigureAwait(false);
        logger.Debug("Collection count rating: {0} -> {1}", box.Name,
            target.HasValue ? target.Value.ToString("0") : "null");
    }
}

#pragma warning restore CA2254
#endif