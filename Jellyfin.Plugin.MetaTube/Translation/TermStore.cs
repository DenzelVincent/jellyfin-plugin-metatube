using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MetaTube.Translation;

/// <summary>
/// 插件本地术语字典：系列、类别译一次后落盘复用，避免同一条目每次刮削都再翻一遍。
/// 首写胜出：已有原文时不覆盖，返回已生效的译文；读写失败抛异常，由 TermTranslationService 降级。
/// </summary>
internal sealed class TermStore : ITermStore
{
    private const string FileName = "metatube-terms.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly object Sync = new();

    private static Dictionary<string, TermEntry> _terms;

    public Task<string> LookupAsync(TermKind kind, string source, CancellationToken cancellationToken)
    {
        lock (Sync)
        {
            var terms = Load();
            return Task.FromResult(terms.TryGetValue(Key(source), out var entry) ? entry.Translation : null);
        }
    }

    public Task<string> SaveAsync(TermKind kind, string source, string translatedText, string engine,
        CancellationToken cancellationToken)
    {
        lock (Sync)
        {
            var terms = Load();
            var key = Key(source);
            if (terms.TryGetValue(key, out var existing))
                return Task.FromResult(existing.Translation);

            terms[key] = new TermEntry
            {
                Translation = translatedText,
                Engine = engine,
                UpdatedAt = DateTime.UtcNow.ToString("O")
            };
            Write(terms);
            return Task.FromResult(translatedText);
        }
    }

    private static string Key(string source)
    {
        return (source ?? string.Empty).Trim();
    }

    private static Dictionary<string, TermEntry> Load()
    {
        if (_terms is not null)
            return _terms;

        var path = GetPath();
        if (!File.Exists(path))
            return _terms = new Dictionary<string, TermEntry>(StringComparer.Ordinal);

        var json = File.ReadAllText(path);
        _terms = JsonSerializer.Deserialize<Dictionary<string, TermEntry>>(json, JsonOptions)
                 ?? new Dictionary<string, TermEntry>(StringComparer.Ordinal);
        return _terms;
    }

    /// <summary>临时文件 + 替换，避免进程中断留下半截 JSON。</summary>
    private static void Write(Dictionary<string, TermEntry> terms)
    {
        var path = GetPath();
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(terms, JsonOptions));
        File.Move(temp, path, true);
    }

    private static string GetPath()
    {
        var dataFolder = Plugin.Instance?.DataFolderPath;
        if (string.IsNullOrWhiteSpace(dataFolder))
            throw new InvalidOperationException("Plugin data folder is unavailable");
        return Path.Combine(dataFolder, FileName);
    }

    private sealed class TermEntry
    {
        [JsonPropertyName("translation")]
        public string Translation { get; set; }

        [JsonPropertyName("engine")]
        public string Engine { get; set; }

        [JsonPropertyName("updatedAt")]
        public string UpdatedAt { get; set; }
    }
}