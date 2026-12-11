using Jellyfin.Plugin.MetaTube.Configuration;
using Jellyfin.Plugin.MetaTube.Translation;
using Xunit;

namespace Jellyfin.Plugin.MetaTube.Tests;

/// <summary>
/// 配置默认值：AVBASE 实名默认关闭（发布镜像不含 AVBASE provider）；
/// 翻译默认沿用上游（关闭、百度引擎）。
/// </summary>
public class PluginConfigurationTests
{
    [Fact]
    public void RealActorNames_DefaultOff()
    {
        Assert.False(new PluginConfiguration().EnableRealActorNames);
    }

    [Fact]
    public void Translation_DefaultsMatchUpstream()
    {
        var config = new PluginConfiguration();
        Assert.Equal(TranslationMode.Disabled, config.TranslationMode);
        Assert.Equal(TranslationEngine.Baidu, config.TranslationEngine);
    }
}
