using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>页面只包含加载占位符，不能把它当作已读到的正文。</summary>
internal sealed class PlaceholderPageException : InvalidOperationException;

/// <summary>从插件已下载的 HTML 提取静态正文，既不渲染网页，也不加载子资源。</summary>
internal static class PageText
{
    /// <summary>识别标签和引号内的属性值，按线性时间处理不可信的网页内容。</summary>
    private static readonly Regex Tags = new(
        """<(?<end>/?)(?<name>[A-Za-z0-9:_!-]+)(?:[^"'<>\x00]|"[^"]*"|'[^']*')*>""",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    /// <summary>按完整属性读取图片地址和说明，忽略其他属性值里看似地址的片段。</summary>
    private static readonly Regex Attributes = new(
        """\s+(?<key>[^\s"'<>/=]+)\s*=\s*(?:"(?<v>[^"]*)"|'(?<v>[^']*)'|(?<v>[^\s"'<>]+))""",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    /// <summary>段落与列表等块元素需要保留分隔，行内标签不应切断任务名称。</summary>
    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "h1", "h2", "h3", "h4", "h5", "h6", "section", "article", "main", "li", "br",
        "tr", "td", "th", "hr", "blockquote", "figure", "figcaption", "dt", "dd", "pre",
    };

    /// <summary>不可见元数据和嵌入内容不作为攻略正文。</summary>
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "template", "noscript", "svg", "iframe", "head",
    };

    /// <summary>以最终交给模型的文字为坐标，兼容从中间继续读取和超出结尾的请求。</summary>
    internal static string Read(string text, bool html, int offset, int? length, Action<string, string>? figure = null)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Empty page");
        if (offset < 0 || length is <= 0) throw new ArgumentException("Invalid range");
        if (html)
        {
            text = Extract(text, figure);
            var label = text.TrimEnd('.', '…').Trim();
            if (label.Equals("Loading", StringComparison.OrdinalIgnoreCase) || label is "加载中" or "正在加载")
                throw new PlaceholderPageException();
        }
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("No static text");
        if (offset >= text.Length) return "";
        return text.Substring(offset, Math.Min(text.Length - offset, length ?? int.MaxValue));
    }

    /// <summary>先识别原始标签，再解码文字实体，避免误删正文里的转义示例。</summary>
    private static string Extract(string html, Action<string, string>? figure)
    {
        var output = new StringBuilder();
        string? hidden = null;
        var cursor = 0;
        foreach (Match tag in Tags.Matches(html))
        {
            if (hidden is null && tag.Index > cursor) output.Append(html, cursor, tag.Index - cursor);
            cursor = tag.Index + tag.Length;
            var name = tag.Groups["name"].Value;
            var closing = tag.Groups["end"].Length != 0;
            if (hidden is not null)
            {
                if (closing && name.Equals(hidden, StringComparison.OrdinalIgnoreCase)) hidden = null;
                continue;
            }
            if (!closing && Hidden.Contains(name) && html[cursor - 2] != '/') hidden = name;
            if (!closing && figure is not null && name.Equals("img", StringComparison.OrdinalIgnoreCase))
                ReadFigure(tag.Value, figure);
            if (Blocks.Contains(name)) output.Append('\n');
        }
        if (hidden is null) output.Append(html, cursor, html.Length - cursor);
        var decoded = WebUtility.HtmlDecode(output.ToString());
        return string.Join('\n', decoded.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>兼容延迟加载的地址，保留原网页的图片顺序。</summary>
    private static void ReadFigure(string tag, Action<string, string> figure)
    {
        var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match attr in Attributes.Matches(tag))
        {
            var value = attr.Groups["v"].Value.Trim();
            if (value.Length > 0) attrs.TryAdd(attr.Groups["key"].Value, WebUtility.HtmlDecode(value));
        }
        var src = attrs.GetValueOrDefault("data-src") ?? attrs.GetValueOrDefault("data-lazy-src") ?? attrs.GetValueOrDefault("src");
        if (src is not null) figure(src, attrs.GetValueOrDefault("alt") ?? attrs.GetValueOrDefault("title") ?? "");
    }
}
