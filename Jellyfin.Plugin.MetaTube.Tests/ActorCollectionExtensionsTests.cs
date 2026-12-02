using Jellyfin.Plugin.MetaTube.Extensions;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.MetaTube.Tests;

/// <summary>
/// 演员合集用到的服务端判据里能离线验证的部分：历史 pid 写法、provider 过滤、片数写入条件。
/// 内存 ProviderIds 是 OrdinalIgnoreCase，任务必须按这个口径筛片，不能再退回大小写敏感的 DB 查询。
/// </summary>
public class ActorCollectionExtensionsTests
{
    [Fact]
    public void HasMetaTubePid_RecognizesLowercaseHistoryKey()
    {
        var movie = new Movie();
        movie.ProviderIds["metatube"] = "javbus:1";

        Assert.True(movie.HasMetaTubePid());
    }

    [Fact]
    public void HasMetaTubePid_RejectsMissingOrEmptyPid()
    {
        var movie = new Movie();
        Assert.False(movie.HasMetaTubePid());

        movie.ProviderIds["MetaTube"] = string.Empty;
        Assert.False(movie.HasMetaTubePid());
    }

    [Fact]
    public void BuildMetaTubeProviderFilter_IncludesBothHistoricalCasings()
    {
        var filter = ActorCollectionExtensions.BuildMetaTubeProviderFilter();

        Assert.Contains("MetaTube", filter.Keys);
        Assert.Contains("metatube", filter.Keys);
    }

    /// <summary>
    /// 片数写入的落库判据：值没变就不写，尤其「两边都是 null」不能算需要写，
    /// 否则关掉开关后每轮还会给每个合集各补一次空值更新。
    /// </summary>
    [Fact]
    public void NeedsCountRatingWrite_FalseWhenBothValuesAreNull()
    {
        Assert.False(ActorCollectionExtensions.NeedsCountRatingWrite(null, null));
    }

    [Fact]
    public void NeedsCountRatingWrite_TrueWhenValueAppearsOrDisappears()
    {
        Assert.True(ActorCollectionExtensions.NeedsCountRatingWrite(null, 12));
        Assert.True(ActorCollectionExtensions.NeedsCountRatingWrite(12, null));
        Assert.True(ActorCollectionExtensions.NeedsCountRatingWrite(12, 13));
    }

    [Fact]
    public void NeedsCountRatingWrite_FalseWhenCountUnchanged()
    {
        Assert.False(ActorCollectionExtensions.NeedsCountRatingWrite(12, 12));
        Assert.False(ActorCollectionExtensions.NeedsCountRatingWrite(0, 0));
    }
}