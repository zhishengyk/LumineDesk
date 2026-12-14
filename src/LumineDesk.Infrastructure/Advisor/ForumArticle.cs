using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>把公开帖的文本、折叠段和插图按原顺序组合，只在当前助手轮次保留。</summary>
internal static class ForumArticle
{
    /// <summary>同一帖子内用图片编号关联图床地址，不把推荐、作者信息或评论当作正文。</summary>
    internal static SiteArticle? Parse(JsonElement hit, string label, Func<string, string, GuideFigure?> figure,
        bool matchTerms = false)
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
        var positions = new List<int>();
        var caption = "";
        var captionStart = 0;
        var structured = Field(post, "structured_content");
        if (structured.Length > 0) Append(structured, true);
        var rendered = parts.ToString();
        var raw = rendered.Trim();
        var preview = Field(post, "content");
        if (raw.Length == 0 && preview.Length == 0) return null;
        var snippet = Section(raw, label, out var numbered);
        var related = snippet is null ? RelatedLine(raw, label) : null;
        if (matchTerms && snippet is null && related is null) related = TopicLine(raw, title, label);
        if (related is not null) snippet = Section(raw, related, out numbered);
        var hasSection = snippet is not null && snippet != raw;
        // 插图位置来自实际的富文本操作，正文中手写的「图号」不会授予读取权限。
        Dictionary<int, GuideFigure>? nearby = null;
        SiteContinuation? following = null;
        if (hasSection && related is null && PictureIndex(rendered, label, positions, figures) is { } index)
        {
            snippet = index.Text;
            nearby = index.Figures;
        }
        else if (snippet is not null && positions.Count > 0)
        {
            var start = rendered.IndexOf(snippet, StringComparison.Ordinal);
            var end = start + snippet.Length;
            var last = -1;
            Dictionary<int, GuideFigure>? later = null;
            for (var i = 0; i < positions.Count; i++)
            {
                var pos = positions[i];
                if (pos < start || pos >= end) continue;
                // 相邻插图同属一个图组。图组后的新文字可能已是另一段，仍可按原编号展开。
                if (hasSection && !numbered && last >= 0 && !rendered.AsSpan(last, pos - last).IsWhiteSpace())
                {
                    (later ??= []).Add(i + 1, figures[i]);
                    continue;
                }
                (nearby ??= []).Add(i + 1, figures[i]);
                last = rendered.IndexOf('\n', pos);
            }
            if (hasSection && !numbered && last >= 0 && last < end && !rendered.AsSpan(last, end - last).IsWhiteSpace())
            {
                following = new(rendered[last..end].Trim(), later);
                snippet = rendered[start..last].Trim();
            }
        }
        var source = new GuideSource(title, "https://www.miyoushe.com/planet/article/" + id, snippet ?? preview, "Miyoushe");
        return new(source, ct =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new GuidePage(raw.Length > 0 ? raw : preview, figures.ToArray()));
        }, related, hasSection, nearby, figures.Count, following);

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
                    parts.Append(insert.GetString());
                    continue;
                }
                if (insert.ValueKind != JsonValueKind.Object) continue;
                if (Field(insert, "image") is { Length: > 0 } picture)
                {
                    // 样式、链接和标点常拆成多个操作。按已拼好的正文取图前整行，连续配图共用该行。
                    var block = parts.ToString(captionStart, parts.Length - captionStart).AsSpan().TrimEnd();
                    if (!block.IsEmpty) caption = block[(block.LastIndexOf('\n') + 1)..].Trim().ToString();
                    captionStart = parts.Length;
                    if (figure(urls.GetValueOrDefault(picture, picture), caption) is { } image)
                    {
                        figures.Add(image);
                        // 富文本通常以换行结束。只留一个分隔符，避免空行提前截断配图。
                        while (parts.Length > 0 && char.IsWhiteSpace(parts[^1])) parts.Length--;
                        parts.Append('\n');
                        positions.Add(parts.Length);
                        parts.Append("[图 ").Append(figures.Count).Append("]\n");
                        captionStart = parts.Length;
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

    /// <summary>编号标题重名时用目录消歧。只列出实际富文本图片，保留全文中的编号和图注，读取仍由助手选择。</summary>
    private static (string Text, Dictionary<int, GuideFigure> Figures)? PictureIndex(
        string text, string label, List<int> positions, List<GuideFigure> figures)
    {
        if (positions.Count == 0 || text.IndexOf(label, StringComparison.OrdinalIgnoreCase) ==
            text.LastIndexOf(label, StringComparison.OrdinalIgnoreCase)) return null;
        var matches = 0;
        var next = 0;
        var index = new StringBuilder("有同名小节，以下是从首次匹配开始的目录和图注。\n");
        var images = new Dictionary<int, GuideFigure>();
        string? previous = null;
        for (var start = 0; start < text.Length;)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            var line = text.AsSpan(start, end - start).Trim();
            if (next < positions.Count && positions[next] == start)
            {
                var picture = figures[next++];
                if (previous is not null)
                {
                    images.Add(next, picture);
                    index.Append(line);
                    if (picture.Caption != previous) index.Append(picture.Caption);
                    index.AppendLine();
                    previous = picture.Caption;
                }
            }
            else if (!line.IsEmpty && Heading(line) is { Success: true } heading)
            {
                if (line[heading.Length..].Trim().Equals(label, StringComparison.OrdinalIgnoreCase)) matches++;
                if (matches > 0)
                {
                    previous = line.ToString();
                    index.AppendLine(previous);
                }
            }
            start = end + 1;
        }
        return matches > 1 && images.Count > 0 ? (index.ToString().TrimEnd(), images) : null;
    }

    /// <summary>兼容数字及字符串形式的图文编号。</summary>
    private static string Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Array ? value.ToString() : "";

    /// <summary>专题多词查询优先定位正文中同时包含全部关键词的原行，其次允许标题补全地点等背景词。</summary>
    private static string? TopicLine(string body, string title, string query)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length < 2) return null;
        var required = terms.Where(word => !title.Contains(word, StringComparison.OrdinalIgnoreCase)).ToArray();
        string? candidate = null;
        foreach (var part in body.AsSpan().EnumerateLines())
        {
            var line = part.Trim().ToString();
            if (terms.All(word => line.Contains(word, StringComparison.OrdinalIgnoreCase))) return line;
            if (candidate is null && required.Length > 0 &&
                required.All(word => line.Contains(word, StringComparison.OrdinalIgnoreCase))) candidate = line;
        }
        return candidate;
    }

    /// <summary>先忽略排版差异。较长的小标题允许一个非数字的字不同，仍提供原行让模型自行核实。</summary>
    private static string? RelatedLine(string text, string label)
    {
        var key = string.Concat(label.Where(char.IsLetterOrDigit));
        if (key.Length == 0) return null;
        string? similar = null;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            var trimmed = line.Trim();
            if (trimmed.Length < key.Length) continue;
            var value = string.Concat(trimmed.ToString().Where(char.IsLetterOrDigit));
            if (value.Contains(key, StringComparison.OrdinalIgnoreCase)) return trimmed.ToString();
            if (similar is not null || key.Length < 6 || value.Length < key.Length) continue;
            var heading = value.AsSpan(value.Length - key.Length);
            if (value.AsSpan(0, value.Length - key.Length).IndexOfAnyExceptInRange('0', '9') >= 0) continue;
            var index = heading.CommonPrefixLength(key.AsSpan());
            if (index < key.Length && char.IsLetter(heading[index]) && char.IsLetter(key[index]) &&
                heading[(index + 1)..].SequenceEqual(key.AsSpan(index + 1))) similar = trimmed.ToString();
        }
        return similar;
    }

    /// <summary>读取一行标题的标记、上级编号和同级序号。空白行不参与判断。</summary>
    private static Match Heading(ReadOnlySpan<char> part)
    {
        const string heading = @"\A(?<bullet>[·•]?)(?<parent>(?:[0-9]+[.．])*)(?<index>[0-9]+)(?:[、.．](?![0-9])|(?=\p{L}))";
        var line = part.TrimStart();
        var end = line.IndexOf('\n');
        return Regex.Match((end < 0 ? line : line[..end]).ToString(), heading, RegexOptions.None, TimeSpan.FromSeconds(1));
    }

    /// <summary>多级标题中允许以 1 开始的连续子列表。只有找到明确相邻的同级标题才扩大原本的预览范围。</summary>
    private static int? NextPeer(string text, int start, int boundary)
    {
        var first = Heading(text.AsSpan(start, boundary - start));
        if (!first.Success || !int.TryParse(first.Groups["index"].Value, out var current)) return null;
        var parent = first.Groups["parent"].Value;
        var child = 0;
        for (var offset = boundary + 1; offset < text.Length;)
        {
            var end = text.IndexOf('\n', offset);
            if (end < 0) end = text.Length;
            var line = text.AsSpan(offset, end - offset).TrimStart();
            if (!line.IsEmpty)
            {
                var next = Heading(line);
                if (next.Success)
                {
                    if (!int.TryParse(next.Groups["index"].Value, out var n)) return null;
                    if (next.Groups["parent"].Value == parent)
                        return n > 0 && n - 1 == current && first.Groups["bullet"].Value == next.Groups["bullet"].Value
                            ? offset : null;
                    if (next.Groups["parent"].Length > 0 || next.Groups["bullet"].Length > 0 || n != child + 1)
                        return null;
                    child = n;
                }
                else if (parent.Length == 0) return null;
            }
            offset = end + 1;
        }
        return null;
    }

    /// <summary>同级标题或空行作为预览边界。从给定位置开始查找，重复小节不复制后方全文。</summary>
    private static readonly Regex Boundary = new(@"\n[ \t]*(?:[·•]?\d+[、.．]|[·•]\d+(?=\p{L})|[（(][一二三四五六七八九十]+[）)]|\r?\n)",
        RegexOptions.None, TimeSpan.FromSeconds(1));

    /// <summary>只接受标题正文恰好为步骤原文、末尾带进度的情形，避免合并另一条含同一关键词的步骤。</summary>
    private static (int Done, int Total)? ProgressHeading(string text, int start, string label)
    {
        var end = text.IndexOf('\n', start);
        var line = text.AsSpan(start, (end < 0 ? text.Length : end) - start).Trim();
        var heading = Heading(line);
        if (!heading.Success) return null;
        var body = line[heading.Length..].TrimStart();
        if (!body.StartsWith(label, StringComparison.OrdinalIgnoreCase)) return null;
        var suffix = body[label.Length..].Trim();
        if (suffix.Length < 5 || (suffix[0], suffix[^1]) is not (('(', ')') or ('（', '）'))) return null;
        var split = suffix.IndexOfAny('/', '／');
        if (split < 2 || !int.TryParse(suffix[1..split], out var done) ||
            !int.TryParse(suffix[(split + 1)..^1], out var total) || done < 0 || total <= 0 || done > total) return null;
        return (done, total);
    }

    /// <summary>保留同一步连续递增的小节及原始进度文字，后续不同步骤仍按同级边界隔开。</summary>
    private static string? Section(string text, string label, out bool numbered)
    {
        numbered = false;
        if (string.IsNullOrWhiteSpace(label)) return null;
        var hit = text.IndexOf(label, StringComparison.OrdinalIgnoreCase);
        if (hit < 0) return null;
        var start = text.LastIndexOf('\n', hit) + 1;
        var current = start;
        var end = text.Length;
        while (true)
        {
            var next = Boundary.Match(text, hit + label.Length);
            end = next.Success ? next.Index : text.Length;
            if (!next.Success || NextPeer(text, current, end) is not { } peer) break;
            numbered = true;
            end = peer;
            if (ProgressHeading(text, current, label) is not { } previous ||
                ProgressHeading(text, peer, label) is not { } following ||
                following.Total != previous.Total || following.Done <= previous.Done) break;
            current = peer;
            hit = text.IndexOf(label, current, StringComparison.OrdinalIgnoreCase);
        }
        return text[start..end].Trim();
    }
}
