namespace Jellyfin.Plugin.MetaTube.Helpers;

/// <summary>
/// 演员合集的纯计划层：分组、身份匹配、差集与阈值。不碰服务端，便于离线单测。
///
/// 身份口径（V3）：演员 = Jellyfin 的 Person 实体。演职行的 PersonInfo.Id 能取到实体时按 Guid 归组，
/// 合集名取 Person.Name；取不到实体时退回 name:归一化名 归组。合集上的自有 pid 写成
/// <c>person:&lt;guid&gt;</c>，演员改名后仍能命中同一个合集，也不与上游的演员来源 pid 混淆。
/// </summary>
public static class ActorCollectionSync
{
    public const string PersonProvider = "person";

    public const string PersonPidPrefix = PersonProvider + ":";

    /// <summary>去重后的演员数达到该值才归入「多人共演」。</summary>
    public const int MultiActorThreshold = 3;

    /// <summary>按片出现的演员引用：PersonId 为 Guid.Empty 表示取不到 Person 实体，只能按名字归组。</summary>
    public readonly record struct ActorRef(Guid MovieId, Guid PersonId, string Name);

    public sealed class ActorGroup
    {
        public string Key { get; init; }

        public Guid PersonId { get; init; }

        public string DisplayName { get; set; }

        public HashSet<string> CreditNames { get; } = new(StringComparer.Ordinal);

        public HashSet<Guid> MovieIds { get; } = new();
    }

    public sealed class ExistingCollection
    {
        public Guid Id { get; init; }

        public string Name { get; init; }

        /// <summary>合集 pid 里解析出的 Person Guid；Guid.Empty 表示没有自有 pid（手建合集或旧版演员 pid）。</summary>
        public Guid PersonId { get; init; }

        public HashSet<Guid> MemberIds { get; set; } = new();
    }

    public enum SyncAction
    {
        None,
        Create,
        Update
    }

    public sealed class SyncPlan
    {
        public SyncAction Action { get; init; }

        public Guid? CollectionId { get; init; }

        public string Name { get; init; }

        public Guid PersonId { get; init; }

        public List<Guid> AddItemIds { get; init; } = new();

        public List<Guid> RemoveItemIds { get; init; } = new();

        public bool NeedsOwnPid { get; init; }

        public bool NameConflict { get; init; }

        public string SkipReason { get; init; }

        public bool HasWork => Action != SyncAction.None || NeedsOwnPid;
    }

    /// <summary>名字归一化：只做去空白与大小写折叠，保持库里的原始写法用于演职名反查。</summary>
    public static string NormalizeName(string name)
    {
        return (name ?? string.Empty).Trim();
    }

    public static bool IsSameName(string left, string right)
    {
        return string.Equals(NormalizeName(left), NormalizeName(right), StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildGroupKey(Guid personId, string name)
    {
        return personId == Guid.Empty
            ? "name:" + NormalizeName(name)
            : "person:" + personId.ToString("D");
    }

    /// <summary>按 Person 身份归组；同一 Person 的多个演职写法合并，CreditNames 保留全部原始写法供反查。</summary>
    public static SortedDictionary<string, ActorGroup> Build(IEnumerable<ActorRef> refs)
    {
        var groups = new SortedDictionary<string, ActorGroup>(StringComparer.Ordinal);
        foreach (var reference in refs)
        {
            var name = NormalizeName(reference.Name);
            if (string.IsNullOrEmpty(name))
                continue;

            var key = BuildGroupKey(reference.PersonId, name);
            if (!groups.TryGetValue(key, out var group))
            {
                group = new ActorGroup
                {
                    Key = key,
                    PersonId = reference.PersonId,
                    DisplayName = name
                };
                groups[key] = group;
            }

            group.CreditNames.Add(name);
            group.MovieIds.Add(reference.MovieId);
        }

        return groups;
    }

    public static bool IsMultiActor(int distinctActorCount)
    {
        return distinctActorCount >= MultiActorThreshold;
    }

    /// <summary>把 pid 字符串编码为 person:&lt;guid&gt;。写合集时直接放进 ProviderIds。</summary>
    public static string EncodePersonPid(Guid personId)
    {
        return PersonPidPrefix + personId.ToString("D");
    }

    /// <summary>
    /// 从已解析的 pid 取出 Person Guid。存储的原始值是 <c>person:&lt;guid&gt;</c>，
    /// <see cref="ProviderId.Parse"/> 会把它拆成 Provider="person"、Id=&lt;guid&gt;，所以这里按 Provider 段判断，
    /// 不能拿 Id 再去匹配前缀（那样永远匹配不到，合集会被当成没有身份）。
    /// </summary>
    public static Guid ParsePersonPid(ProviderId pid)
    {
        if (pid is null || !string.Equals(pid.Provider, PersonProvider, StringComparison.OrdinalIgnoreCase))
            return Guid.Empty;

        return Guid.TryParse(pid.Id, out var id) ? id : Guid.Empty;
    }

    /// <summary>从原始 pid 值解析 Person Guid，仅供没有走 ProviderId 解析的调用方使用。</summary>
    public static Guid ParsePersonPid(string rawPid)
    {
        var value = rawPid ?? string.Empty;
        if (!value.StartsWith(PersonPidPrefix, StringComparison.OrdinalIgnoreCase))
            return Guid.Empty;

        return Guid.TryParse(value[PersonPidPrefix.Length..], out var id) ? id : Guid.Empty;
    }

    /// <summary>
    /// 现有合集索引：自有 pid 按 Person Guid 索引；其余（无 pid / 旧版演员 pid）按合集名索引，
    /// 用于接管用户手建或旧 fork 留下的同名合集。名字命中但两边 Person 不同时视为冲突，不接管。
    /// </summary>
    public sealed class Index
    {
        private readonly IReadOnlyList<ExistingCollection> _collections;
        private readonly Dictionary<Guid, ExistingCollection> _byPerson = new();
        private readonly Dictionary<string, ExistingCollection> _byName = new(StringComparer.OrdinalIgnoreCase);

        public Index(IReadOnlyList<ExistingCollection> collections)
        {
            _collections = collections ?? Array.Empty<ExistingCollection>();
            foreach (var collection in _collections)
            {
                if (collection.PersonId != Guid.Empty)
                    _byPerson.TryAdd(collection.PersonId, collection);

                var name = NormalizeName(collection.Name);
                if (!string.IsNullOrEmpty(name))
                    _byName.TryAdd(name, collection);
            }
        }

        public IReadOnlyList<ExistingCollection> Collections => _collections;

        public ExistingCollection Find(ActorGroup group, out bool nameConflict)
        {
            nameConflict = false;

            if (group.PersonId != Guid.Empty && _byPerson.TryGetValue(group.PersonId, out var byPid))
                return byPid;

            if (!_byName.TryGetValue(NormalizeName(group.DisplayName), out var byName))
                return null;

            // 同名但属于另一个 Person：不接管，避免把别人的合集成员一并改掉。
            if (group.PersonId != Guid.Empty && byName.PersonId != Guid.Empty &&
                byName.PersonId != group.PersonId)
            {
                nameConflict = true;
                return null;
            }

            return byName;
        }
    }

    /// <summary>
    /// 计算一组演员的写入计划。
    /// scannedIds 是本次扫描到的 MetaTube 影片（按库白名单过滤后），移除只发生在它之内，
    /// 用户手工塞进的其它条目永远不会被自动删除。阈值只门控创建，已有合集跌破阈值仍继续对齐。
    /// </summary>
    public static SyncPlan Plan(ActorGroup group, ExistingCollection existing, IReadOnlySet<Guid> scannedIds,
        int minMovieCount)
    {
        var threshold = Math.Max(minMovieCount, 1);
        var target = group.MovieIds;
        var name = NormalizeName(group.DisplayName);
        var needsOwnPid = group.PersonId != Guid.Empty &&
                          (existing is null || existing.PersonId != group.PersonId);

        if (existing is null)
        {
            if (target.Count < threshold)
            {
                return new SyncPlan
                {
                    Action = SyncAction.None,
                    Name = name,
                    PersonId = group.PersonId,
                    SkipReason = $"{name} has {target.Count} movie(s), below threshold {threshold}"
                };
            }

            return new SyncPlan
            {
                Action = SyncAction.Create,
                Name = name,
                PersonId = group.PersonId,
                AddItemIds = target.OrderBy(id => id).ToList()
            };
        }

        // 服务端偶发给回 null（仓库没开可空注解）：空成员集按「全要加」算，空扫描范围按「什么都不移除」算。
        var members = existing.MemberIds ?? new HashSet<Guid>();
        var add = target.Where(id => !members.Contains(id)).OrderBy(id => id).ToList();
        var remove = members
            .Where(id => scannedIds is not null && scannedIds.Contains(id) && !target.Contains(id))
            .OrderBy(id => id)
            .ToList();

        // 仅补写身份 pid 也是一次写库动作，按 Update 计，日志与返回值才不会漏掉它。
        var action = add.Count > 0 || remove.Count > 0 || needsOwnPid ? SyncAction.Update : SyncAction.None;
        return new SyncPlan
        {
            Action = action,
            CollectionId = existing.Id,
            Name = name,
            PersonId = group.PersonId,
            AddItemIds = add,
            RemoveItemIds = remove,
            NeedsOwnPid = needsOwnPid
        };
    }

    /// <summary>「多人共演」「无演员影片」等固定名合集的差集计划：合集名即身份，没有 Person pid。</summary>
    public sealed class AuxPlan
    {
        public bool Create { get; init; }

        public Guid? CollectionId { get; init; }

        public List<Guid> AddItemIds { get; init; } = new();

        public List<Guid> RemoveItemIds { get; init; } = new();
    }

    public static AuxPlan PlanAux(IReadOnlyCollection<Guid> targetIds, IReadOnlyCollection<Guid> removeScopeIds,
        ExistingCollection existing)
    {
        var target = new HashSet<Guid>(targetIds ?? Array.Empty<Guid>());
        if (existing is null)
        {
            return new AuxPlan
            {
                Create = target.Count > 0,
                AddItemIds = target.OrderBy(id => id).ToList()
            };
        }

        var scope = new HashSet<Guid>(removeScopeIds ?? Array.Empty<Guid>());
        var members = existing.MemberIds ?? new HashSet<Guid>();
        return new AuxPlan
        {
            CollectionId = existing.Id,
            AddItemIds = target.Where(id => !members.Contains(id)).OrderBy(id => id).ToList(),
            RemoveItemIds = members.Where(id => scope.Contains(id) && !target.Contains(id))
                .OrderBy(id => id).ToList()
        };
    }

    public enum CoverAction
    {
        Skip,
        CopyPersonImage,
        FetchGallery
    }

    /// <summary>封面计划：Person 有本地图且与指纹不符 → 复制；没有本地图且合集缺图 → 回落相册。</summary>
    public static CoverAction PlanCover(bool hasPersonImage, bool upToDate)
    {
        if (upToDate)
            return CoverAction.Skip;

        return hasPersonImage ? CoverAction.CopyPersonImage : CoverAction.FetchGallery;
    }
}