using LumineDesk.Core.Ports;

namespace LumineDesk.Core.Agent;

/// <summary>同一助手工作者内按画面检索过去的观察。仅在观察线程访问，不决定动作或任务成败。</summary>
internal sealed class SceneRecall
{
    /// <summary>保存观察位置与已有的低分辨率签名。观察文字和回执仍然从历史原表读取。</summary>
    private readonly List<(int Index, int[] Signature)> _views = [];

    /// <summary>只登记已处理的观察，不重复登记回执和尝试状态更新。</summary>
    internal void Add(int index, int[] signature) => _views.Add((index, signature));

    /// <summary>按采样点的亮度平均绝对差寻找此前相近画面，排除已单独提供的上一轮，平局时选最近一次。</summary>
    internal EarlierView? Find(int[] signature, double at, IReadOnlyList<ProgressNote> history)
    {
        if (signature.Length == 0) return null;
        long best = long.MaxValue;
        var match = -1;
        for (var i = _views.Count - 2; i >= 0; i--)
        {
            var (index, previous) = _views[i];
            if (previous.Length != signature.Length) continue;
            long total = 0;
            for (var j = 0; j < signature.Length && total < best; j++)
                total += Math.Abs((long)signature[j] - previous[j]);
            if (total >= best) continue;
            best = total;
            match = index;
            if (total == 0) break;
        }
        if (match < 0) return null;
        var note = history[match];
        // 只有对应观察紧随的服务回执才算已送达，不能把 plan 或未送达的文字当作已尝试。
        var next = match + 1 < history.Count ? history[match + 1] : null;
        var receipt = next is { State: "attempt" } && next.TurnId == note.TurnId && next.Run == note.Run ? next : null;
        return new(match + 1, note.FrameId, Math.Max(0, at - note.At), Math.Round(best / (double)signature.Length, 2),
            note.Evidence, receipt?.Attempt, receipt?.Expected, receipt?.Outcome, receipt?.Evidence);
    }
}
