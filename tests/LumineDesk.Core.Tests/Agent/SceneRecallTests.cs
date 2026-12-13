using LumineDesk.Core.Agent;
using LumineDesk.Core.Ports;

namespace LumineDesk.Core.Tests.Agent;

/// <summary>回放相似画面与交接回执。检索结果不包含动作判断。</summary>
public sealed class SceneRecallTests
{
    /// <summary>带稳定轮次标记的观察记录。</summary>
    private static ProgressNote Note(int frame) =>
        new("", $"view {frame}", "plan", "", "", "unknown", "watching", frame, frame, "run", TurnId: $"t{frame}");

    /// <summary>重见旧画面时按原始历史下标读取最新回执，忽略与它更近的上一帧。</summary>
    [Fact]
    public void ReturnsClosestOlderObservationWithUpdatedReceipt()
    {
        var index = new SceneRecall();
        var history = new List<ProgressNote> { Note(5), Note(10) };
        index.Add(0, [1, 100]);
        index.Add(1, [5, 3]);
        history.Add(Note(10) with { State = "attempt", Attempt = "try door", Expected = "open", Outcome = "pending" });
        history.Add(Note(15));
        index.Add(3, [1, 88]);
        history.Add(Note(18));
        index.Add(4, [4, 1]);
        history[2] = history[2] with { Outcome = "failed", Evidence = "still closed" };
        Assert.Equal(new EarlierView(2, 10, 10, 1.5, "view 10", "try door", "open", "failed", "still closed"),
            index.Find([4, 1], 20, history));
    }

    /// <summary>平局保留较近观察。未送达、其他轮次或其他会话的尝试均不能拼接成已执行建议。</summary>
    [Theory]
    [InlineData("undelivered", "run", "t2")]
    [InlineData("attempt", "run", "t3")]
    [InlineData("attempt", "other", "t2")]
    public void DoesNotInventDelivery(string state, string run, string turn)
    {
        var index = new SceneRecall();
        ProgressNote[] notes = [Note(1), Note(2), Note(2) with
            { State = state, Run = run, TurnId = turn, Attempt = "never" }, Note(3)];
        foreach (var i in new[] { 0, 1, 3 }) index.Add(i, [9]);
        Assert.Equal(new EarlierView(2, 2, 1, 0, "view 2", null, null, null, null), index.Find([9], 3, notes));
    }

    /// <summary>只有上一张图，或候选缺失、尺寸不同，均不提供参考。</summary>
    [Fact]
    public void SkipsMissingOrIncompatibleViews()
    {
        var index = new SceneRecall();
        ProgressNote[] notes = [Note(1), Note(2)];
        index.Add(0, [1, 2]);
        Assert.Null(index.Find([1, 2], 3, notes));
        index.Add(1, [1]);
        Assert.Null(index.Find([], 3, notes));
        Assert.Null(index.Find([1], 3, notes));
    }
}
