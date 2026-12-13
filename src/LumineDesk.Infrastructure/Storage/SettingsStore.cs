using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using Microsoft.Extensions.Logging;

namespace LumineDesk.Infrastructure.Storage;

/// <summary>
/// 设置的读写：snake_case JSON，原子写入，API Key 加密保存。防抖由调用方（界面层）负责。
/// </summary>
public sealed class SettingsStore
{
    /// <summary>加密后的 API Key 前缀。</summary>
    private const string ProtectedPrefix = "protected:";

    /// <summary>序列化选项。</summary>
    public static JsonSerializerOptions SerializerOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>调试选项在设置文件中的属性名（不保存）。</summary>
    private static readonly string DebugPropertyName = JsonNamingPolicy.SnakeCaseLower.ConvertName(nameof(AppSettings.Debug));

    /// <summary>设置文件路径。</summary>
    private readonly string _path;

    /// <summary>加密器。</summary>
    private readonly ISecretProtector _protector;

    /// <summary>日志。</summary>
    private readonly ILogger _logger;

    /// <summary>创建存储。</summary>
    public SettingsStore(string path, ISecretProtector protector, ILogger<SettingsStore> logger)
    {
        _path = path;
        _protector = protector;
        _logger = logger;
    }

    /// <summary>读取设置；文件不存在时返回默认值。</summary>
    /// <exception cref="JsonException">文件内容不是合法的设置。</exception>
    public AppSettings Load()
    {
        if (!File.Exists(_path))
        {
            return new AppSettings();
        }

        var node = ReadDocument();
        // 迁移旧搜索选项，保留自建服务选择，避免未知枚举破坏整份设置。
        if (node["supervisor"] is JsonObject supervisor && supervisor["provider"] is JsonValue provider &&
            provider.TryGetValue<string>(out var name))
        {
            if (name.ToLowerInvariant() is "native" or "exa") supervisor["provider"] = "auto";
            else if (name.ToLowerInvariant() is "sear_xng" or "searxng") supervisor["provider"] = "custom";
        }
        var settings = node.Deserialize<AppSettings>(SerializerOptions) ?? new AppSettings();

        // 调试选项只在本次运行有效：旧版本保存过的值也不读取，启动时全部关闭。
        settings.Debug = new DebugSettings();
        settings.ModelServer.ApiKey = Unprotect(settings.ModelServer.ApiKey);
        settings.Supervisor.ApiKey = Unprotect(settings.Supervisor.ApiKey);
        return settings;
    }

    /// <summary>独立读取两套服务的密钥，不把失效的密文发送给服务。</summary>
    private string? Unprotect(string? apiKey)
    {
        if (apiKey is not null && apiKey.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
        {
            try
            {
                return _protector.Unprotect(apiKey[ProtectedPrefix.Length..]);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Cannot decrypt the saved API key; please enter it again.");
                return null;
            }
        }

        return apiKey;
    }

    /// <summary>读取原始对象以保留未知字段和密钥密文。解析失败时不覆盖外部文件。</summary>
    private JsonObject ReadDocument() =>
        JsonNode.Parse(File.ReadAllText(_path),
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
        as JsonObject ?? throw new JsonException($"Expected a settings object in {_path}");

    /// <summary>提取用于比较的持久化字段，排除仅对本次会话有效的调试选项。</summary>
    private static JsonObject PersistentFields(AppSettings settings)
    {
        var node = JsonSerializer.SerializeToNode(settings, SerializerOptions)!.AsObject();
        node.Remove(DebugPropertyName);
        return node;
    }

    /// <summary>首次写入完整设置。提供上次的界面快照时，仅向最新磁盘内容合并本地变化。</summary>
    public void Save(AppSettings settings, AppSettings? previous = null)
    {
        var node = PersistentFields(settings);
        var merged = false;
        if (previous is not null)
        {
            var before = PersistentFields(previous);
            if (JsonNode.DeepEquals(before, node))
            {
                return;
            }

            if (File.Exists(_path))
            {
                var latest = ReadDocument();
                // 省略 games 表示使用全部内置配置，空字典则表示用户已清空列表。
                if (!latest.ContainsKey("games") && !JsonNode.DeepEquals(before["games"], node["games"]))
                {
                    latest["games"] = JsonSerializer.SerializeToNode(AppSettings.CreateDefaultGames(), SerializerOptions);
                }

                MergeChanges(latest, before, node);
                latest.Remove(DebugPropertyName);
                node = latest;
                merged = true;
            }
        }

        Protect(node, "model_server", !merged || previous!.ModelServer.ApiKey != settings.ModelServer.ApiKey);
        Protect(node, "supervisor", !merged || previous!.Supervisor.ApiKey != settings.Supervisor.ApiKey);
        AtomicFile.WriteAllText(_path, node.ToJsonString(SerializerOptions));
    }

    /// <summary>本机输入始终加密，保留未编辑的外部密文。</summary>
    private void Protect(JsonObject node, string section, bool keyFromClient)
    {
        if (node[section]?["api_key"]?.GetValue<string>() is { Length: > 0 } key &&
            (keyFromClient || !key.StartsWith(ProtectedPrefix, StringComparison.Ordinal)))
        {
            node[section]!["api_key"] = ProtectedPrefix + _protector.Protect(key);
        }
    }

    /// <summary>递归合并对象和字典，数组作为单项替换。仅删除界面明确移除的键。</summary>
    private static void MergeChanges(JsonObject target, JsonObject before, JsonObject current)
    {
        foreach (var (name, _) in before)
        {
            if (!current.ContainsKey(name))
            {
                target.Remove(name);
            }
        }

        foreach (var (name, value) in current)
        {
            if (before.TryGetPropertyValue(name, out var old) && JsonNode.DeepEquals(old, value))
            {
                continue;
            }

            if (value is JsonObject child)
            {
                if (target[name] is not JsonObject nested)
                {
                    nested = new JsonObject();
                    target[name] = nested;
                }

                MergeChanges(nested, old as JsonObject ?? new JsonObject(), child);
            }
            else
            {
                target[name] = value?.DeepClone();
            }
        }
    }
}
