using System.Text.Json;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>助手后台线程写入的本地调用记录。只接收工具白名单字段，不记录模型请求和图像。</summary>
public sealed class AdvisorTrace(string directory)
{
    /// <summary>多个工作者交替退出时，确保每行完整写入。</summary>
    private readonly object _gate = new();
    /// <summary>保留中文，换行符仍由 JSON 转义。</summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>文件名只允许会话编号。记录失败不影响游戏或下一次观察。</summary>
    internal void Append(string run, string turnId, int frame, string kind, object data, string? secret)
    {
        try
        {
            var file = Guid.TryParseExact(run, "N", out var id) ? id.ToString("N") : "other";
            var row = JsonSerializer.Serialize(new { at = DateTimeOffset.Now, run, turnId, frame, kind, data }, Json);
            if (!string.IsNullOrWhiteSpace(secret))
                row = row.Replace(JsonSerializer.Serialize(secret.Trim(), Json)[1..^1], "[redacted]", StringComparison.Ordinal);
            lock (_gate)
            {
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, file + ".jsonl"), row + Environment.NewLine);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or JsonException) { }
    }
}
