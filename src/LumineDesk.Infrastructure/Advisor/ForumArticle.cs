using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>把公开帖的文本、折叠段和插图按原顺序组合，只在当前助手轮次保留。</summary>
internal static class ForumArticle
{
    /// <summary>同一帖子内用图片编号关联图床地址，不把推荐、作者信息或评论当作正文。</summary>
    internal static SiteArticle? Parse(JsonElement hit, string label, Func<string, string, GuideFigure?> figure)
    {
        var post = hit.GetProperty("post");
        var id = Field(post, "post_id");
        var title = Field(post, "subject");
        if (!Regex.IsMatch(id, @"\A[0-9]+\z") || title.Length == 0) return null;
        var urls = new Dictionary<string, string>();
        if (hit.TryGetProperty("image_list", out var images) && images.ValueKind == JsonValueKind.Array)
            foreach (var image in images.EnumerateArray())
                if (Field(image, "image_id") is { Length: > 0 } key) urls[key] = Field(image, "url");

        var parts = new StringBuilder();
        var figures = new List<GuideFigure>();
        var caption = "";
        var structured = Field(post, "structured_content");
        if (structured.Length > 0) Append(structured, true);
        var raw = parts.ToString().Trim();
        var preview = Field(post, "content");
        if (raw.Length == 0 && preview.Length == 0) return null;
        var snippet = Section(raw, label) ?? preview;
        var source = new GuideSource(title, "https://www.miyoushe.com/ys/article/" + id, snippet, "Miyoushe");
        return new(source, ct =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new GuidePage(raw.Length > 0 ? raw : preview, figures.ToArray()));
        });

        // 米游社将折叠标题和内容各编码成一个富文本数组，旧帖可能只有备用纯文本。
        void Append(string json, bool allowFold)
        {
            if (string.IsNullOrWhiteSpace(json)) return;
            JsonElement inserts;
            try { inserts = JsonSerializer.Deserialize<JsonElement>(json); }
            catch (JsonException) { return; }
            if (inserts.ValueKind != JsonValueKind.Array) return;
            foreach (var op in inserts.EnumerateArray())
            {
                if (op.ValueKind != JsonValueKind.Object || !op.TryGetProperty("insert", out var insert)) continue;
                if (insert.ValueKind == JsonValueKind.String)
                {
                    var s = insert.GetString() ?? "";
                    parts.Append(s);
                    caption = s.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? caption;
                    continue;
                }
                if (insert.ValueKind != JsonValueKind.Object) continue;
                if (Field(insert, "image") is { Length: > 0 } picture)
                {
                    if (figure(urls.GetValueOrDefault(picture, picture), caption) is { } image)
                    {
                        figures.Add(image);
                        parts.Append("\n[图 ").Append(figures.Count).Append("]\n");
                    }
                    continue;
                }
                if (allowFold && insert.TryGetProperty("fold", out var fold) && fold.ValueKind == JsonValueKind.Object)
                {
                    parts.AppendLine();
                    Append(Field(fold, "title"), false);
                    var before = parts.Length;
                    Append(Field(fold, "content"), false);
                    if (parts.Length > before) { parts.AppendLine(); continue; }
                }
                parts.AppendLine(Field(insert, "backup_text"));
            }
        }
    }

    /// <summary>兼容数字及字符串形式的图文编号。</summary>
    private static string Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Array ? value.ToString() : "";

    /// <summary>返回命中的小节，完整正文和图号仍可按需读取。无匹配时不把标题当正文。</summary>
    internal static string? Section(string text, string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var hit = text.IndexOf(label, StringComparison.OrdinalIgnoreCase);
        if (hit < 0) return null;
        var start = text.LastIndexOf('\n', hit) + 1;
        var next = Regex.Match(text[(hit + label.Length)..], @"\n[ \t]*(?:\d+[、.．]|[（(][一二三四五六七八九十]+[）)]|\n)",
            RegexOptions.None, TimeSpan.FromSeconds(1));
        var end = next.Success ? hit + label.Length + next.Index : text.Length;
        return text[start..end].Trim();
    }
}
