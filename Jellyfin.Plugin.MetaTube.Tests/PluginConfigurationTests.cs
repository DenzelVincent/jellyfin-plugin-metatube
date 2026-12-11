using Jellyfin.Plugin.MetaTube.Configuration;
using Xunit;

namespace Jellyfin.Plugin.MetaTube.Tests;

/// <summary>
/// 配置默认值：AVBASE 实名默认关闭（发布镜像不含 AVBASE provider），
/// OpenAI 主引擎请求间隔默认 1 秒。
/// </summary>
public class PluginConfigurationTests
{
    [Fact]
    public void RealActorNames_DefaultOff()
    {
        Assert.False(new PluginConfiguration().EnableRealActorNames);
    }

    [Fact]
    public void OpenAiRequestInterval_DefaultsTo1000()
    {
        Assert.Equal(1000, new PluginConfiguration().OpenAiRequestIntervalMs);
    }
}
