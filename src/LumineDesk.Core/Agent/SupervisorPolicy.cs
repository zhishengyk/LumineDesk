using System.Text.RegularExpressions;
using LumineDesk.Core.Ports;

namespace LumineDesk.Core.Agent;

/// <summary>基于多次画面和近期动作判断停滞。所有游戏复用一套规则。</summary>
internal sealed class SupervisorPolicy
{
    /// <summary>当前子目标，用于隔离不同阶段的证据。</summary>
    private string _objective = "";

    /// <summary>连续出现同一停滞判断的次数。</summary>
    private int _blocked;

    /// <summary>连续明确完成的次数。</summary>
    private int _complete;

    /// <summary>本阶段近期发过的建议，用于避免重复。</summary>
    private readonly Queue<string> _attempts = new();

    /// <summary>最近一次干预时间。</summary>
    private double _suggested = double.NegativeInfinity;

    /// <summary>上一次检索时间，同一阶段限频。</summary>
    private double _searched = double.NegativeInfinity;

    /// <summary>下一张画面可以核对的候选资料。</summary>
    public GuideSource[] Sources { get; private set; } = [];

    /// <summary>只保留有限的检索摘要。</summary>
    public void SetSources(GuideSource[] results) => Sources = results.Take(6).ToArray();

    /// <summary>只接受公开任务短语，过滤网址、账号、密钥片段和长数字串。</summary>
    private static bool PublicTerms(string query) =>
        query.Length is >= 3 and <= 90 &&
        Regex.IsMatch(query, @"^[\p{L}\p{N} ·《》\-_'’，、]+$") &&
        !Regex.IsMatch(query, @"(?i)\d{5}|uid|token|password|api[_ ]?key|sk-|账号|密码|密钥");

    /// <summary>引用使用一开始的序号。仅接受不同主机、不同内容的匹配资料。</summary>
    private GuideSource[] Verify(int[] ids)
    {
        var candidates = ids.Distinct().Where(i => i > 0 && i <= Sources.Length).Select(i => Sources[i - 1])
            .DistinctBy(item => new Uri(item.Url).Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(item => item.Snippet.Trim()).ToArray();
        return candidates.Length >= 2 ? candidates : [];
    }

    /// <summary>证据不足时沉默，重复动作仍有进展时不纠偏。</summary>
    public SupervisorDecision Evaluate(Assessment value, string[] actions, double now, bool search)
    {
        var same = value.Objective == _objective;
        if (!same)
        {
            _objective = value.Objective;
            _blocked = _complete = 0;
            _attempts.Clear();
            Sources = [];
        }

        var evidence = value.Evidence.Length > 0 && value.Objective.Length > 0;
        _complete = evidence && value.State == "complete" ? _complete + 1 : 0;
        _blocked = evidence && value.State == "blocked" ? _blocked + 1 : 0;
        if (_blocked == 0)
        {
            Sources = [];
            return new(_complete >= 2 ? "complete" : value.State == "progress" ? "progress" : "watching");
        }

        var repeating = actions.Length >= 4 && actions.Distinct().Count() <= actions.Length / 2;
        if (_blocked < (repeating ? 2 : 3))
        {
            return new("watching");
        }

        var references = Verify(value.Citations);
        var hasSources = Sources.Length > 0;
        var verified = references.Length > 0;
        var canAdvise = value.Hint.Length is > 1 and <= 175 && value.Expected.Length > 0 &&
            !value.Hint.Any(c => char.IsControl(c) || c is '<' or '>') &&
            (!_attempts.Contains(value.Hint) && now - _suggested >= 15) &&
            (hasSources ? verified : value.Citations.Length == 0);

        // 先核对资料再给提示，避免未经核实的猜测占用纠偏冷却时间。
        if (search && !hasSources && now - _searched >= 60 && PublicTerms(value.Query))
        {
            _searched = now;
            return new("blocked", Query: value.Query);
        }

        if (canAdvise)
        {
            _suggested = now;
            _attempts.Enqueue(value.Hint);
            if (_attempts.Count > 4)
            {
                _attempts.Dequeue();
            }
        }

        // 不让失配的资料在以后污染纯视觉判断。
        Sources = [];
        return new("blocked", canAdvise, null, verified ? "verified" : hasSources ? "unverified" : "", references);
    }
}

/// <summary>一次观察产生的可执行决定，检索与实时提示可独立推进。</summary>
internal sealed record SupervisorDecision(string Phase, bool Suggest = false, string? Query = null,
    string SearchStatus = "", GuideSource[]? References = null);
