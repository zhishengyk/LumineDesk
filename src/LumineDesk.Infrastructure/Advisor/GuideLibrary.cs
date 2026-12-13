using System.Text.Json;
using System.Text.RegularExpressions;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>只读取当前游戏的本机攻略。路径由应用指定，模型只使用条目编号。</summary>
public sealed class GuideLibrary(string directory)
{
    /// <summary>图片随资料保存在 JSON 内，查询文本时不向模型发送图片字节。</summary>
    internal sealed record Illustration(string Caption, GuideImage Image);

    /// <summary>步骤与别名用于检索，出处仅供引用。</summary>
    internal sealed record Entry(string Id, string Title, string[] Steps, string Text, string Source,
        Illustration[]? Images = null)
    {
        /// <summary>只在步骤原文或标题完全相同时允许跨观察复用。</summary>
        internal bool Matches(string? step) => !string.IsNullOrEmpty(step) &&
            Steps.Prepend(Title).Contains(step, StringComparer.OrdinalIgnoreCase);

        /// <summary>画面识别有时读错一个字。给出同长度候选原文，短词和精确命中无需猜测。</summary>
        internal string? Similar(string? step)
        {
            if (step is not { Length: >= 3 } || Matches(step)) return null;
            foreach (var label in Steps.Prepend(Title))
            {
                if (label.Length != step.Length) continue;
                var differences = 0;
                for (var i = 0; i < label.Length && differences <= 1; ++i)
                    if (char.ToUpperInvariant(label[i]) != char.ToUpperInvariant(step[i])) differences++;
                if (differences == 1) return label;
            }
            return null;
        }
    }

    /// <summary>一次观察内使用同一份资料，下一轮可以直接加载新版本。</summary>
    internal sealed record Catalog(string Status, Entry[] Entries)
    {
        /// <summary>步骤原文优先，其次为查询中出现的完整步骤，再按标题和正文中的关键词排序。</summary>
        internal Entry[] Find(string query, string? step, int? count)
        {
            if (count <= 0) throw new ArgumentException("Invalid result count");
            IEnumerable<Entry> results = Entries;
            if (query.Length > 0 || !string.IsNullOrEmpty(step))
            {
                var combined = query + " " + step;
                var terms = Regex.Split(combined, @"[\s\p{P}]+").Where(s => s.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var ranked = Entries.Select(entry =>
                {
                    var labels = entry.Steps.Prepend(entry.Title);
                    var label = string.IsNullOrEmpty(step) ? query : step;
                    var exact = entry.Matches(label);
                    var similar = !exact && entry.Similar(label) is not null;
                    var phrase = labels.Where(label => combined.Contains(label, StringComparison.OrdinalIgnoreCase))
                        .Select(label => label.Length).DefaultIfEmpty().Max();
                    var score = terms.Sum(t => labels.Any(label => label.Contains(t, StringComparison.OrdinalIgnoreCase))
                        ? 2 * t.Length : entry.Text.Contains(t, StringComparison.OrdinalIgnoreCase) ? t.Length : 0);
                    return (entry, exact, similar, phrase, score);
                });
                results = ranked.Where(m => m.exact || m.similar || m.phrase > 0 || m.score > 0)
                    .OrderByDescending(m => m.exact).ThenByDescending(m => m.similar).ThenByDescending(m => m.phrase)
                    .ThenByDescending(m => m.score).Select(m => m.entry);
            }
            return (count is { } n ? results.Take(n) : results).ToArray();
        }
    }

    /// <summary>拒绝无效标识、重解析点、重复编号和无出处的资料，出错时不回退到网络。</summary>
    internal Catalog Open(string game)
    {
        if (string.IsNullOrEmpty(game) || !Regex.IsMatch(game, @"\A[a-zA-Z0-9_-]+\z")) return new("invalid_game", []);
        try
        {
            var path = Path.Combine(directory, game + ".json");
            if (!File.Exists(path)) return new("missing", []);
            if (((File.GetAttributes(directory) | File.GetAttributes(path)) & FileAttributes.ReparsePoint) != 0)
                return new("invalid", []);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var entries = JsonSerializer.Deserialize<Entry[]>(file, AdvisorTools.Json);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (entries is null || entries.Any(e => e is null || string.IsNullOrWhiteSpace(e.Id) || !ids.Add(e.Id) ||
                string.IsNullOrWhiteSpace(e.Title) || string.IsNullOrWhiteSpace(e.Text) ||
                !GuideSearch.PublicUrl(e.Source) || e.Steps is null || e.Steps.Any(string.IsNullOrWhiteSpace) ||
                e.Images?.Any(i => i?.Image?.Content is null || !FreeResearch.ValidImage(i.Image)) == true))
                return new("invalid", []);
            return new("ready", entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new("invalid", []);
        }
    }
}
