using Jellyfin.Plugin.MetaTube.Helpers;
using Xunit;

namespace Jellyfin.Plugin.MetaTube.Tests;

/// <summary>
/// 演员合集的离线防线：身份归组、合集匹配、差集、阈值与封面计划。
/// 这里全部是纯计算，服务端调用只能实机验；这些用例必须能在没有 Jellyfin 进程的环境下把逻辑卡死。
/// </summary>
public class ActorCollectionSyncTests
{
    private static readonly Guid A = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid B = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid C = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid D = Guid.Parse("44444444-4444-4444-4444-444444444444");

    /// <summary>一条「某影片里的某演员」：PersonId 为空表示取不到 Person 实体，只能按名字归组。</summary>
    private static ActorCollectionSync.ActorRef Ref(Guid movieId, Guid personId, string name)
    {
        return new(movieId, personId, name);
    }

    private static ActorCollectionSync.ActorGroup Group(string displayName, Guid personId, params Guid[] movieIds)
    {
        var group = new ActorCollectionSync.ActorGroup
        {
            Key = ActorCollectionSync.BuildGroupKey(personId, displayName),
            PersonId = personId,
            DisplayName = displayName
        };
        // MovieIds 是只读属性，只能这样填。
        group.MovieIds.UnionWith(movieIds);
        return group;
    }

    private static ActorCollectionSync.ExistingCollection Existing(Guid id, string name, Guid personId = default,
        params Guid[] memberIds)
    {
        return new()
        {
            Id = id,
            Name = name,
            PersonId = personId,
            MemberIds = new HashSet<Guid>(memberIds)
        };
    }

    private static HashSet<Guid> Scanned(params Guid[] ids)
    {
        return new HashSet<Guid>(ids);
    }

    [Fact]
    // 空名演员丢弃：演员替换表把演员置空时库里留下的就是空显示名。
    public void Build_IgnoresBlankActorNames()
    {
        Assert.Empty(ActorCollectionSync.Build(new[]
        {
            Ref(A, D, ""), Ref(A, D, "   "), Ref(A, Guid.Empty, null)
        }));
    }

    [Fact]
    // 身份口径 V3：同一个 Person 的多个影片归到 person:&lt;guid&gt; 一组，与演职写法无关。
    public void Build_GroupsByPersonIdRegardlessOfCreditName()
    {
        var groups = ActorCollectionSync.Build(new[]
        {
            Ref(A, D, "Yui Hatsumi"), Ref(B, D, "Yui")
        });

        var group = Assert.Single(groups.Values);
        Assert.Equal("person:" + D.ToString("D"), group.Key);
        Assert.Equal(D, group.PersonId);
        Assert.Equal("Yui Hatsumi", group.DisplayName);
        Assert.Equal(new[] { A, B }, group.MovieIds.OrderBy(x => x));
    }

    [Fact]
    // 演员改名不拆组：Person.Name 变了，Identity 还是同一个 Person。
    public void Build_RenameDoesNotSplitPersonGroup()
    {
        var before = ActorCollectionSync.Build(new[] { Ref(A, D, "旧艺名"), Ref(B, D, "旧艺名") });
        var after = ActorCollectionSync.Build(new[] { Ref(A, D, "新艺名"), Ref(B, D, "新艺名") });

        Assert.Equal(before.Keys, after.Keys);
        Assert.Equal("新艺名", Assert.Single(after.Values).DisplayName);
    }

    [Fact]
    // 两个同名但不同 Person 的演员各自成组：合集名可能重复，身份不合并。
    public void Build_KeepsSameNameDifferentPersonsSeparate()
    {
        var groups = ActorCollectionSync.Build(new[]
        {
            Ref(A, C, "同名"), Ref(B, D, "同名")
        });

        Assert.Equal(2, groups.Count);
        Assert.Contains(groups, pair => pair.Value.PersonId == C);
        Assert.Contains(groups, pair => pair.Value.PersonId == D);
    }

    [Fact]
    // 取不到 Person 实体时退回 name:归一化名；不同大小写按库里写法分组，不做跨人猜测。
    public void Build_FallsBackToNameKeyWhenPersonIdMissing()
    {
        var groups = ActorCollectionSync.Build(new[]
        {
            Ref(A, Guid.Empty, " Alice "), Ref(B, Guid.Empty, "Alice")
        });

        var group = Assert.Single(groups.Values);
        Assert.Equal("name:Alice", group.Key);
        Assert.Equal(Guid.Empty, group.PersonId);
        Assert.Equal("Alice", group.DisplayName);
        Assert.Equal(new[] { A, B }, group.MovieIds.OrderBy(x => x));
    }

    [Fact]
    // 设计 D1：一部影片可同时归属多个演员合集。
    public void Build_PutsOneMovieInEveryActorGroup()
    {
        var groups = ActorCollectionSync.Build(new[]
        {
            Ref(A, C, "演员甲"), Ref(A, D, "演员乙")
        });

        Assert.Equal(2, groups.Count);
        Assert.All(groups.Values, group => Assert.Contains(A, group.MovieIds));
    }

    [Fact]
    // 同一 Person 的多个演职写法都要留在 CreditNames 里，供按演职名反查影片。
    public void Build_KeepsEveryCreditNameUnderOnePersonGroup()
    {
        var group = Assert.Single(ActorCollectionSync.Build(new[]
        {
            Ref(A, D, "第一写法"), Ref(B, D, "第二写法")
        }).Values);

        Assert.Equal(new[] { "第一写法", "第二写法" }, group.CreditNames.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    // 合集 pid 的落库格式固定为 person:&lt;guid&gt;；读回时必须按 Provider 段解析，
    // 否则 GetPid 把 person 当 provider、guid 当 id 后永远解析不出 Person。
    public void PersonPid_EncodesAndParsesThroughProviderId()
    {
        var raw = ActorCollectionSync.EncodePersonPid(D);
        var pid = ProviderId.Parse(raw);

        Assert.Equal("person:" + D.ToString("D"), raw);
        Assert.Equal(ActorCollectionSync.PersonProvider, pid.Provider);
        Assert.Equal(D, ActorCollectionSync.ParsePersonPid(pid));
        Assert.Equal(D, ActorCollectionSync.ParsePersonPid(raw));
    }

    [Fact]
    // 普通演员 pid 不能被当成人合集的身份；Guid 形状的演员 id 也不行。
    public void ParsePersonPid_RejectsActorPidAndMalformedValues()
    {
        Assert.Equal(Guid.Empty, ActorCollectionSync.ParsePersonPid(ProviderId.Parse("Gfriends:abc")));
        Assert.Equal(Guid.Empty,
            ActorCollectionSync.ParsePersonPid(ProviderId.Parse("Gfriends:" + D.ToString("D"))));
        Assert.Equal(Guid.Empty, ActorCollectionSync.ParsePersonPid(ProviderId.Parse("person:not-a-guid")));
        Assert.Equal(Guid.Empty, ActorCollectionSync.ParsePersonPid((ProviderId)null));
    }

    [Fact]
    // 用户改过合集名时按 Person 命中：只对齐成员，不改名。
    public void Index_PersonHitWinsOverName()
    {
        var renamed = Existing(D, "我改过的名字", C, A);
        var index = new ActorCollectionSync.Index(new[] { renamed });

        Assert.Same(renamed, index.Find(Group("有栖", C, B), out var conflict));
        Assert.False(conflict);
    }

    [Fact]
    // 复用用户手建的同名合集；都命中不了才新建。
    public void Index_FallsBackToNameHit()
    {
        var manual = Existing(D, "有栖", memberIds: A);
        var index = new ActorCollectionSync.Index(new[] { manual });

        Assert.Same(manual, index.Find(Group("有栖", C, B), out var conflict));
        Assert.False(conflict);
        Assert.Null(index.Find(Group("别人", C, B), out _));
    }

    [Fact]
    // 同名但合集属于另一个 Person：不接管，标记冲突，交给新建处理。
    public void Index_ReportsNameConflictForDifferentPerson()
    {
        var other = Existing(D, "有栖", B, A, B);
        var index = new ActorCollectionSync.Index(new[] { other });
        var group = Group("有栖", C, A, B, C);

        var existing = index.Find(group, out var conflict);

        Assert.Null(existing);
        Assert.True(conflict);
        Assert.Equal(ActorCollectionSync.SyncAction.Create,
            ActorCollectionSync.Plan(group, existing, Scanned(A, B, C), 3).Action);
    }

    [Fact]
    // 同名合集没有 Person pid（手建或旧 fork）：允许复用，但计划里必须要求补写 pid。
    public void Index_NameHitWithoutPersonIdIsNotAConflict()
    {
        var manual = Existing(D, "有栖", memberIds: A);
        var index = new ActorCollectionSync.Index(new[] { manual });
        var group = Group("有栖", C, A, B);

        var existing = index.Find(group, out var conflict);
        var plan = ActorCollectionSync.Plan(group, existing, Scanned(A, B), 3);

        Assert.False(conflict);
        Assert.Same(manual, existing);
        Assert.True(plan.NeedsOwnPid);
    }

    [Fact]
    // 设计 D3 + D12：阈值只门控创建。
    public void Plan_SkipsCreationBelowThreshold()
    {
        var plan = ActorCollectionSync.Plan(Group("有栖", C, A, B), null, Scanned(A, B), 3);

        Assert.Equal(ActorCollectionSync.SyncAction.None, plan.Action);
        Assert.NotEmpty(plan.SkipReason);
    }

    [Fact]
    public void Plan_CreatesWithAllMembersWhenThresholdReached()
    {
        var plan = ActorCollectionSync.Plan(Group("有栖", C, A, B, C), null, Scanned(A, B, C), 3);

        Assert.Equal(ActorCollectionSync.SyncAction.Create, plan.Action);
        Assert.Equal("有栖", plan.Name);
        Assert.Equal(C, plan.PersonId);
        Assert.Null(plan.CollectionId);
        Assert.Equal(new[] { A, B, C }, plan.AddItemIds.OrderBy(x => x));
        Assert.Empty(plan.RemoveItemIds);
    }

    [Fact]
    // 阈值设 1 等价于「不做过滤」。
    public void Plan_CreatesForEveryActorWhenThresholdIsOne()
    {
        Assert.Equal(ActorCollectionSync.SyncAction.Create,
            ActorCollectionSync.Plan(Group("有栖", C, A), null, Scanned(A), 1).Action);
    }

    [Fact]
    public void Plan_NormalizesInvalidThresholdToOne()
    {
        Assert.Equal(ActorCollectionSync.SyncAction.Create,
            ActorCollectionSync.Plan(Group("有栖", C, A), null, Scanned(A), 0).Action);
    }

    [Fact]
    // 跌破阈值不回收、永不删除合集实体（设计 D12 / 4.3）。
    public void Plan_KeepsAligningExistingCollectionBelowThreshold()
    {
        var existing = Existing(D, "有栖", C, A, B, C);
        var plan = ActorCollectionSync.Plan(Group("有栖", C, A), existing, Scanned(A, B, C), 3);

        Assert.Equal(ActorCollectionSync.SyncAction.Update, plan.Action);
        Assert.Equal(new[] { B, C }, plan.RemoveItemIds.OrderBy(x => x));
        Assert.Empty(plan.AddItemIds);
    }

    [Fact]
    // 幂等的判定点：重复跑任务不产生写库，身份已一致时也不再要求补 pid。
    public void Plan_DoesNothingWhenMembersAndIdentityMatch()
    {
        var existing = Existing(D, "有栖", C, A, B);
        var plan = ActorCollectionSync.Plan(Group("有栖", C, A, B), existing, Scanned(A, B), 3);

        Assert.Equal(ActorCollectionSync.SyncAction.None, plan.Action);
        Assert.Null(plan.SkipReason);
        Assert.False(plan.NeedsOwnPid);
        Assert.False(plan.HasWork);
    }

    [Fact]
    // 防一次同步吃掉用户手工整理的合集（设计 4.2-4）。
    public void Plan_RemovalLimitedToScannedMovies()
    {
        var handAdded = Guid.NewGuid();
        var existing = Existing(D, "有栖", C, A, B, handAdded);
        var plan = ActorCollectionSync.Plan(Group("有栖", C, A, C), existing, Scanned(A, B, C), 3);

        Assert.Equal(new[] { C }, plan.AddItemIds);
        Assert.Equal(new[] { B }, plan.RemoveItemIds);
    }

    [Fact]
    // 单片增量同步只把「本批影片」放进移除作用域：现有合集里的其它影片不参与差集。
    public void Plan_IncrementalScopeOnlyAddsPendingMovie()
    {
        var existing = Existing(D, "有栖", C, A, B, C);
        var plan = ActorCollectionSync.Plan(Group("有栖", C, D), existing, Scanned(D), 3);

        Assert.Equal(ActorCollectionSync.SyncAction.Update, plan.Action);
        Assert.Equal(new[] { D }, plan.AddItemIds);
        Assert.Empty(plan.RemoveItemIds);
    }

    [Fact]
    // 同名命中来的手建合集没有身份 pid：补写它封面才解析得到。
    public void Plan_RequestsOwnPidWhenNameHitHasNoPersonId()
    {
        var manual = Existing(D, "有栖", memberIds: A);
        var plan = ActorCollectionSync.Plan(Group("有栖", C, A), manual, Scanned(A), 3);

        Assert.True(plan.NeedsOwnPid);
        Assert.Equal(ActorCollectionSync.SyncAction.Update, plan.Action);
    }

    [Fact]
    // 「手工条目不动」只保护扫描范围外的条目：范围内的影片本次不含这位演员，就正常移除。
    public void Plan_RemovesInScopeHandAddedMember()
    {
        var existing = Existing(D, "有栖", C, A, B);
        var plan = ActorCollectionSync.Plan(Group("有栖", C, A), existing, Scanned(A, B, C), 3);

        Assert.Empty(plan.AddItemIds);
        Assert.Equal(new[] { B }, plan.RemoveItemIds);
    }

    [Fact]
    // 服务端给回 null（LinkedChildren 实际可空，仓库又没开可空注解）不能把纯计算崩掉：
    // 空成员集按「全要加」算，空范围按「什么都不移除」算。
    public void Plan_ToleratesNullMemberSetAndNullScanScope()
    {
        var noMembers = Existing(D, "有栖", C);
        noMembers.MemberIds = null;
        var plan = ActorCollectionSync.Plan(Group("有栖", C, A, B), noMembers, null, 3);

        Assert.Equal(ActorCollectionSync.SyncAction.Update, plan.Action);
        Assert.Equal(new[] { A, B }, plan.AddItemIds.OrderBy(x => x));
        Assert.Empty(plan.RemoveItemIds);
        Assert.False(plan.NameConflict);
    }

    [Fact]
    // 「无演员影片」/「多人共演」合集不存在且有目标影片：新建并一次收全。
    public void PlanAux_CreatesWhenMissingAndHasTargets()
    {
        var plan = ActorCollectionSync.PlanAux(new[] { B, A }, Array.Empty<Guid>(), null);

        Assert.True(plan.Create);
        Assert.Equal(new[] { A, B }, plan.AddItemIds);
        Assert.Empty(plan.RemoveItemIds);
    }

    [Fact]
    // 没有目标影片、合集也不存在：不建空合集。
    public void PlanAux_DoesNotCreateWhenNoTargets()
    {
        var plan = ActorCollectionSync.PlanAux(Array.Empty<Guid>(), Array.Empty<Guid>(), null);

        Assert.False(plan.Create);
        Assert.Empty(plan.AddItemIds);
        Assert.Empty(plan.RemoveItemIds);
    }

    [Fact]
    // 只增补目标影片、只移除移除作用域内的成员；手工加入且不在作用域的条目不动。
    public void PlanAux_AddsAndRemovesOnlyWithinRemoveScope()
    {
        var existing = Existing(D, "无演员影片", memberIds: new[] { A, B, C });

        var plan = ActorCollectionSync.PlanAux(new[] { A, D }, new[] { B }, existing);

        Assert.False(plan.Create);
        Assert.Equal(D, plan.CollectionId.Value);
        Assert.Equal(new[] { D }, plan.AddItemIds);
        Assert.Equal(new[] { B }, plan.RemoveItemIds);
    }

    [Fact]
    // 演员有 Person 主图且合集已经一致：零写盘。
    public void PlanCover_SkipsWhenCollectionAlreadyMatchesPersonImage()
    {
        Assert.Equal(ActorCollectionSync.CoverAction.Skip, ActorCollectionSync.PlanCover(true, true));
    }

    [Fact]
    // 演员有 Person 主图但合集不一致：以演员的图为准，复制覆盖。
    public void PlanCover_CopiesPersonImageWhenCollectionDiffers()
    {
        Assert.Equal(ActorCollectionSync.CoverAction.CopyPersonImage, ActorCollectionSync.PlanCover(true, false));
    }

    [Fact]
    // 演员没有 Person 主图、合集已有可用本地封面：不反复下载相册图。
    public void PlanCover_KeepsExistingCoverWhenPersonHasNoImage()
    {
        Assert.Equal(ActorCollectionSync.CoverAction.Skip, ActorCollectionSync.PlanCover(false, true));
    }

    [Fact]
    // 演员没有 Person 主图、合集也没有图：才回落到相册第一张，避免合集空白。
    public void PlanCover_FallsBackToGalleryOnlyWhenCoverMissing()
    {
        Assert.Equal(ActorCollectionSync.CoverAction.FetchGallery,
            ActorCollectionSync.PlanCover(false, false));
    }

    [Fact]
    // 「多人共演」只按去重后的演员数判定，阈值固定为 3。
    public void IsMultiActor_UsesDistinctActorThreshold()
    {
        Assert.Equal(3, ActorCollectionSync.MultiActorThreshold);
        Assert.True(ActorCollectionSync.IsMultiActor(3));
        Assert.True(ActorCollectionSync.IsMultiActor(4));
        Assert.False(ActorCollectionSync.IsMultiActor(2));
        Assert.False(ActorCollectionSync.IsMultiActor(0));
    }
}