using System.Text.Json.Serialization;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>一次已送达建议与当前截图之间的执行记录。只整理确认完成的输入，不判断建议效果。</summary>
internal sealed record ExecutionFeedback(int FromActionId, int? LastActionId, int CompletedBatches,
    IReadOnlyList<ExecutionFeedback.Segment> Segments, string[]? RetainedAfterLastBatch,
    [property: JsonIgnore] HistoryFrame? DeliveryFrame)
{
    /// <summary>连续的按键组合。位移仅累计该组合实际按住期间的切片，额外保持时间单列。</summary>
    internal sealed record Segment(int From, int To, IReadOnlyList<string> Keys, int Slices = 0, long Dx = 0, long Dy = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long WheelUp = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long WheelDown = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] double ExtraHoldMs = 0);

    /// <summary>按交接编号从历史快照取出可能涉及的批次。读页由新到旧，反馈按执行顺序排列。</summary>
    internal static ExecutionFeedback Collect(IAdvisorHistory history, int first, int current, double capturedAt)
    {
        var batches = history.Read(new("actions", current - first, Before: current)).Actions ?? [];
        var segments = new List<Segment>();
        Segment? active = null;
        ExecutedBatch? last = null;
        var count = 0;
        foreach (var batch in batches.Reverse())
        {
            if (batch.Id < first || batch.Id >= current || batch.End is not { } end || end > capturedAt) continue;
            if (last?.Id != batch.Id - 1) Flush();
            last = batch;
            count++;
            foreach (var slice in batch.Slices) Add(batch.Id, slice.Keys, slice);
            if (batch.ExtendedKeys is { Length: > 0 } held && batch.ExtensionMs is > 0)
                Add(batch.Id, held, null, batch.ExtensionMs.Value);
            // 相邻两批都出现了相同按键，也可能在交接时已松开。
            if (active is { Keys.Count: > 0 } part &&
                (batch.RetainedKeys is null || !part.Keys.All(batch.RetainedKeys.Contains))) Flush();
        }
        Flush();
        var frame = history.Read(new("frames", 1, Ids: [first])).Frames?.FirstOrDefault(f => f.Id == first);
        return new(first, last?.Id, count, segments, last?.RetainedKeys, frame);

        /// <summary>静止空片也会断开前后两次按下。空键位移则是独立的鼠标移动。</summary>
        void Add(int id, IReadOnlyList<string> keys, ActionSlice? slice, double extraMs = 0)
        {
            if (active is not null && !active.Keys.SequenceEqual(keys)) Flush();
            if (keys.Count == 0 && slice is { Dx: 0, Dy: 0, Wheel: 0 }) { Flush(); return; }
            active ??= new(id, id, keys);
            var wheel = (long)(slice?.Wheel ?? 0);
            active = active with
            {
                To = id, Slices = active.Slices + (slice is null ? 0 : 1),
                Dx = active.Dx + (slice?.Dx ?? 0), Dy = active.Dy + (slice?.Dy ?? 0),
                WheelUp = active.WheelUp + Math.Max(0, wheel), WheelDown = active.WheelDown + Math.Max(0, -wheel),
                ExtraHoldMs = Math.Round(active.ExtraHoldMs + extraMs, 2),
            };
        }

        /// <summary>保留每段的原始批次号，助手可按编号查阅完整切片和画面。</summary>
        void Flush()
        {
            if (active is not null) segments.Add(active);
            active = null;
        }
    }
}
