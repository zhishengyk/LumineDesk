using System.Text.Json;
using LumineDesk.Core.Ports;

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

    /// <summary>只反序列化公开结果，忽略动作、游戏记忆和模型回复。</summary>
    private sealed record ResultRow(string? Kind, string? Run, ResultData? Data);

    /// <summary>旧编号和可抓取标志不参与授权。</summary>
    private sealed record ResultData(GuideSource?[]? Results);

    /// <summary>仅为显式启用的当前会话读公开资料。目录和文件名都不接受模型提供的路径。</summary>
    internal string? Reference(AdvisorInput input)
    {
        if (!input.AllowReferenceUpdates || !Guid.TryParseExact(input.History?.Index.Run, "N", out var run))
            return input.SessionReference;
        var path = Path.Combine(directory, run.ToString("N") + ".reference.txt");
        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return input.SessionReference;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(file, new System.Text.UTF8Encoding(false, true), false);
            var text = reader.ReadToEnd().TrimStart('\uFEFF').Trim();
            if (text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) return input.SessionReference;
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {
            return input.SessionReference;
        }
    }

    /// <summary>从任务已有日志中复用原始检索结果。按词组覆盖程度排序，同一来源只返回一次。</summary>
    internal GuideSource[] FindSaved(IEnumerable<Guid> runs, GuideRequest request, string? step, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var terms = request.Query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var matches = new Dictionary<string, (GuideSource Source, int Score)>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            token.ThrowIfCancellationRequested();
            var name = run.ToString("N");
            try
            {
                using var file = new FileStream(Path.Combine(directory, name + ".jsonl"), FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(file);
                while (reader.ReadLine() is { } line)
                {
                    token.ThrowIfCancellationRequested();
                    if (!line.Contains("\"search_results\"", StringComparison.Ordinal)) continue;
                    ResultRow? row;
                    try { row = JsonSerializer.Deserialize<ResultRow>(line, Json); }
                    catch (JsonException) { continue; }
                    if (row?.Run != name || row.Kind != "search_results" || row.Data?.Results is not { } hits) continue;
                    foreach (var hit in hits)
                    {
                        if (hit is not { Via: "FreeResearch", Title: not null, Snippet: not null } ||
                            !GuideSearch.Fetchable(hit)) continue;
                        var content = hit.Title + "\n" + hit.Snippet;
                        var score = terms.Where(t => content.Contains(t, StringComparison.OrdinalIgnoreCase)).Sum(t => t.Length);
                        if (!string.IsNullOrWhiteSpace(step) && content.Contains(step, StringComparison.OrdinalIgnoreCase))
                            score += step.Length;
                        if (score > 0 && (!matches.TryGetValue(hit.Url, out var prior) || score >= prior.Score))
                            matches[hit.Url] = (hit with { Via = "FreeResearchCache" }, score);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        token.ThrowIfCancellationRequested();
        // 标题中的特有词比大量页面共有的游戏名更有区分力，仍保留所有命中。
        var weights = terms.Select(term => (term, frequency: matches.Values.Count(m =>
            m.Source.Title.Contains(term, StringComparison.OrdinalIgnoreCase))))
            .Where(t => t.frequency > 0)
            .Select(t => (t.term, weight: t.term.Length * Math.Log((matches.Count + 1d) / t.frequency))).ToArray();
        var ranked = matches.Values.OrderByDescending(m => !string.IsNullOrWhiteSpace(step) &&
                (m.Source.Title + "\n" + m.Source.Snippet).Contains(step, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => m.Score + weights.Where(t =>
                m.Source.Title.Contains(t.term, StringComparison.OrdinalIgnoreCase)).Sum(t => t.weight))
            .Select(m => m.Source);
        return (request.Count is { } count ? ranked.Take(count) : ranked).ToArray();
    }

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
