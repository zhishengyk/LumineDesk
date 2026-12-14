using System.Text;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>在当前游戏的本地经验里按标题、别名和正文检索，无需联网或调用嵌入模型。</summary>
internal static class ExperienceSearch
{
    /// <summary>优先完整匹配，随后按命中的词和连续汉字对数量排序。同分时新修订的在前。</summary>
    internal static IEnumerable<ExperienceEntry> Find(ExperienceEntry[] entries, string query)
    {
        var phrase = query.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        var terms = phrase.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
        var pairs = new HashSet<string>();
        for (var i = 1; i < phrase.Length; i++)
            if (phrase[i - 1] is >= '\u3400' and <= '\u9fff' && phrase[i] is >= '\u3400' and <= '\u9fff')
                pairs.Add(phrase.Substring(i - 1, 2));

        return entries.Reverse().Select(entry =>
        {
            var names = string.Join('\n', entry.Aliases.Prepend(entry.Title))
                .Normalize(NormalizationForm.FormKC).ToUpperInvariant();
            var text = string.Join('\n', names, entry.Context, entry.Experience, entry.Verification)
                .Normalize(NormalizationForm.FormKC).ToUpperInvariant();
            return new { entry, title = names.Contains(phrase), whole = text.Contains(phrase),
                words = terms.Count(text.Contains), partial = pairs.Count(text.Contains) };
        }).Where(m => m.words > 0 || m.partial > 0)
            .OrderByDescending(m => m.title).ThenByDescending(m => m.whole)
            .ThenByDescending(m => m.words).ThenByDescending(m => m.partial).Select(m => m.entry);
    }
}
