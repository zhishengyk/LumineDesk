using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>把观察快照中的执行批次整理为按键次数，不负责判定操作的用途或效果。</summary>
internal static class InputOverview
{
    /// <summary>三个区间共用一次顺序扫描。按下计一次，连续跨批次保留的键仍属于同一次按下。</summary>
    internal static object? Collect(AdvisorInput input)
    {
        if (input.History is not { } history || history.Index.Actions is not { Count: > 0, First: int first }) return null;
        var from = Math.Max(first, input.TaskStart?.FrameId ?? first);
        if (from < 1 || from >= input.FrameId) return null;
        var prior = input.PreviousObservation?.Run == history.Index.Run ? input.PreviousObservation.FrameId : null;
        var similar = input.ClosestEarlierView?.FrameId;
        if (prior < from || prior >= input.FrameId) prior = null;
        if (similar < from || similar >= input.FrameId) similar = null;
        var keys = new Dictionary<string, (long Total, long Similar, long Recent)>(StringComparer.OrdinalIgnoreCase);
        // 多取前一批，避免把跨越统计起点的长按计作新输入。
        var page = history.Read(new("actions", input.FrameId - from + 1, Before: input.FrameId));
        ExecutedBatch? last = null;
        var batches = 0;
        foreach (var batch in (page.Actions ?? []).Reverse())
        {
            if (batch.Id < from - 1 || batch.Id >= input.FrameId || batch.End is not { } end || end > input.At) continue;
            if (batch.Id >= from) batches++;
            IReadOnlyList<string> held = last?.Id == batch.Id - 1 && batch.At - last.End is >= 0 and <= 1
                ? last.RetainedKeys ?? [] : [];
            last = batch;
            if (batch.Id < from) continue;
            foreach (var slice in batch.Slices)
            {
                foreach (var key in slice.Keys)
                    if (!held.Contains(key, StringComparer.OrdinalIgnoreCase)) Add(key, 1);
                if (slice.Wheel != 0) Add(slice.Wheel > 0 ? "WheelUp" : "WheelDown", Math.Abs((long)slice.Wheel));
                held = slice.Keys;
            }
            if (batch.ExtensionMs > 0 && batch.ExtendedKeys is { } extended)
                foreach (var key in extended)
                    if (!held.Contains(key, StringComparer.OrdinalIgnoreCase)) Add(key, 1);

            // 各区间的边界均为采集在输入之前的画面编号。
            void Add(string key, long count)
            {
                var value = keys.GetValueOrDefault(key);
                value.Total += count;
                if (batch.Id >= similar) value.Similar += count;
                if (batch.Id >= prior) value.Recent += count;
                keys[key] = value;
            }
        }
        return new
        {
            fromFrame = from, batches,
            keyDowns = keys.ToDictionary(p => p.Key, p => p.Value.Total),
            similarFrame = similar, sinceSimilar = similar is null ? null :
                keys.Where(p => p.Value.Similar > 0).ToDictionary(p => p.Key, p => p.Value.Similar),
            previousFrame = prior, sincePrevious = prior is null ? null :
                keys.Where(p => p.Value.Recent > 0).ToDictionary(p => p.Key, p => p.Value.Recent),
        };
    }
}
