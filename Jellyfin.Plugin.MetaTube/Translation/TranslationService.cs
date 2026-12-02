using Jellyfin.Plugin.MetaTube.Configuration;
using Jellyfin.Plugin.MetaTube.Metadata;

namespace Jellyfin.Plugin.MetaTube.Translation;

/// <summary>
/// 按四个勾选项翻译影片元数据。标题/简介每次直译；系列、类别先查本地术语字典。
/// 演员名永不翻译（演员名由上游刮削链路决定，翻译会破坏以 Person.Name 为准的合集口径）。
/// 主引擎固定 OpenAI 兼容接口，失败回退辅引擎；用户取消直接上抛，不触发回退。
/// </summary>
public static class TranslationService
{
    /// <summary>目标语言固定为简体中文，配置页不提供语言选择。</summary>
    public const string TargetLanguage = "zh-CN";

    private const string JapaneseLanguageCode = "ja";

    private static readonly TranslationEngineChain Chain =
        new(new ServerTranslationEngine(), () => Plugin.Instance.Configuration);

    private static readonly TermTranslationService Terms =
        new(new TermStore(), new EngineTextTranslator());

    private static PluginConfiguration Configuration => Plugin.Instance.Configuration;

    /// <summary>四个勾选任一开启即启用翻译；全不勾时完全不触碰元数据。</summary>
    public static bool IsEnabled
    {
        get
        {
            var config = Configuration;
            return config.TranslateTitle || config.TranslateSummary || config.TranslateSeries ||
                   config.TranslateGenre;
        }
    }

    public static async Task TranslateAsync(MovieInfo m, string language, CancellationToken cancellationToken,
        Action<string> log = null)
    {
        log ??= _ => { };

        // 目标语言是日语时跳过：源站内容本就以日语为主，翻回日语没有意义。
        if (string.Equals(language, JapaneseLanguageCode, StringComparison.OrdinalIgnoreCase))
        {
            log("Skip translation: metadata language is Japanese");
            return;
        }

        var config = Configuration;

        await LogResolvedModelAsync(cancellationToken, log).ConfigureAwait(false);

        if (config.TranslateTitle && !string.IsNullOrWhiteSpace(m.Title))
            m.Title = await TranslateFieldSafeAsync(m.Title, cancellationToken, log).ConfigureAwait(false);

        if (config.TranslateSummary && !string.IsNullOrWhiteSpace(m.Summary))
            m.Summary = await TranslateFieldSafeAsync(m.Summary, cancellationToken, log).ConfigureAwait(false);

        if (config.TranslateSeries && !string.IsNullOrWhiteSpace(m.Series))
            m.Series = await Terms.ResolveAsync(TermKind.Series, m.Series, cancellationToken, log)
                .ConfigureAwait(false);

        if (config.TranslateGenre && m.Genres?.Any() == true)
        {
            var genres = new string[m.Genres.Length];
            for (var i = 0; i < m.Genres.Length; i++)
                genres[i] = await Terms.ResolveAsync(TermKind.Genre, m.Genres[i], cancellationToken, log)
                    .ConfigureAwait(false);
            m.Genres = genres;
        }
    }

    /// <summary>术语直译入口：失败必须抛出，TermTranslationService 靠异常区分「失败」与「译文同原文」。</summary>
    internal static Task<EngineTranslation> TranslateTermAsync(string text, CancellationToken cancellationToken)
    {
        return Chain.TranslateAsync(text, cancellationToken);
    }

    private static async Task<string> TranslateFieldSafeAsync(string text, CancellationToken cancellationToken,
        Action<string> log)
    {
        try
        {
            return (await Chain.TranslateAsync(text, cancellationToken, log).ConfigureAwait(false)).Text;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            log($"Translate field error: {e.Message}, keep original text");
            return text;
        }
    }

    /// <summary>主引擎密钥已填但没填模型时先探一次，便于日志里看到实际使用的模型。</summary>
    private static async Task LogResolvedModelAsync(CancellationToken cancellationToken, Action<string> log)
    {
        var config = Configuration;
        if (string.IsNullOrWhiteSpace(config.OpenAiApiKey) || !string.IsNullOrWhiteSpace(config.OpenAiModel))
            return;

        try
        {
            var model = await OpenAiHelper.ResolveModelAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(model))
                log($"OpenAI model not configured, auto detected: {model}");
            else
                log("OpenAI model not configured and auto detection failed");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            log($"OpenAI model auto detection error: {e.Message}");
        }
    }
}