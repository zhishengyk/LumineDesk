using System.Text.RegularExpressions;
using LumineDesk.Core.Ports;

namespace LumineDesk.Core.Agent;

/// <summary>只校验模型调用的字段、权限和引用，不根据动作或任务状态推断是否卡住。</summary>
internal sealed class SupervisorPolicy
{
    /// <summary>下一张画面可以核对的候选资料。</summary>
    public GuideSource[] Sources { get; private set; } = [];

    /// <summary>只保留有限的检索摘要。</summary>
    public void SetSources(GuideSource[] results) => Sources = results.Take(6).ToArray();

    /// <summary>只接受公开任务短语，过滤网址、账号、密钥片段和长数字串。</summary>
    private static bool PublicTerms(string query) =>
        query.Length is >= 3 and <= 90 &&
        Regex.IsMatch(query, @"^[\p{L}\p{N} ·《》\-_'’，、]+$") &&
        !Regex.IsMatch(query, @"(?i)\d{5}|uid|token|password|api[_ ]?key|sk-|账号|密码|密钥");

    /// <summary>搜索和纠偏由模型显式选择。查询结果留给模型在下一张画面上使用。</summary>
    public SupervisorDecision Evaluate(Assessment value, bool search)
    {
        var phase = value.State is "progress" or "blocked" or "complete" ? value.State : "watching";
        var sources = Sources;
        Sources = [];
        if (search && PublicTerms(value.Query))
        {
            return new(phase, Query: value.Query);
        }

        var ids = value.Citations.Distinct().ToArray();
        if (ids.Any(id => id < 1 || id > sources.Length))
        {
            return new(phase, SearchStatus: "unverified");
        }

        var references = ids.Select(i => sources[i - 1]).ToArray();
        var suggest = value.Hint.Length is > 1 and <= 175 && value.Expected.Length > 0 &&
            !value.Hint.Any(c => char.IsControl(c) || c is '<' or '>');
        return new(phase, suggest, SearchStatus: references.Length > 0 ? "verified" : "", References: references);
    }
}

/// <summary>一次观察产生的可执行决定，检索与实时提示可独立推进。</summary>
internal sealed record SupervisorDecision(string Phase, bool Suggest = false, string? Query = null,
    string SearchStatus = "", GuideSource[]? References = null);
