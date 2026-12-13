using System.Text.Json.Nodes;
using LumineDesk.Core.Agent;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;

namespace LumineDesk.Core.Tests.Agent;

/// <summary>验证历史只读接口的编号、分页、动作精度与资源边界。</summary>
public sealed class SessionHistoryTests
{
    /// <summary>建立带稀疏决策和精确键鼠切片的执行记录。</summary>
    private static void Add(SessionHistory history, int id, string status = "executed")
    {
        history.Capture(id - 1, id, [(byte)id]);
        history.Started(id - 1, [new ActionSlice(18, -43, 2, ["f", "mouse1"]), ActionSlice.Empty]);
        history.Commit(new JsonObject
        {
            ["observation_index"] = id - 1, ["action_status"] = status,
            ["action_started_at_unix"] = id + 0.1, ["action_finished_at_unix"] = id + 0.3,
            ["thought"] = id % 2 == 0 ? $"Decision {id}" : "",
            ["raw_output"] = "private fields must not be returned",
        });
    }

    /// <summary>可以读取超过十二批动作，翻页与新增动作互不影响。</summary>
    [Fact]
    public void ReadsRequestedHistoryAcrossPages()
    {
        var journal = new SessionHistory();
        var notes = new List<ProgressNote>();
        for (var i = 1; i <= 137; i++)
        {
            Add(journal, i);
            notes.Add(new("goal", i.ToString(), "", "", "", "unknown", "watching"));
        }
        var view = journal.Snapshot(notes, 138);
        Add(journal, 138);
        Assert.Equal(137, view.Index.Actions.Count);
        Assert.Equal(137, view.Index.LastExecutedKeyFrame!["f"]);
        Assert.Equal(137, view.Index.LastExecutedKeyFrame["mouse1"]);
        var latest = view.Read(new("actions", 23)).Actions!;
        Assert.Equal(23, latest.Length);
        Assert.Equal(137, latest[0].Id);
        Assert.Equal((18, -43, 2), (latest[0].Slices[0].Dx, latest[0].Slices[0].Dy, latest[0].Slices[0].Wheel));
        Assert.Equal(["f", "mouse1"], latest[0].Slices[0].Keys);
        Assert.Equal(137.1, latest[0].At);
        Assert.Equal(137, view.Read(new("actions", 500)).Actions!.Length);
        Assert.Equal(137, view.Read(new("frames", 500)).Frames!.Length);
        var page = view.Read(new("actions", 107));
        var tail = view.Read(new("actions", 500, page.NextBefore));
        Assert.Null(tail.NextBefore);
        Assert.Equal(Enumerable.Range(1, 137).Reverse(), page.Actions!.Concat(tail.Actions!).Select(x => x.Id));
        Assert.Equal(137, view.Read(new("observations", 16)).Observations![0].Id);
        Assert.Equal(16, view.Read(new("observations", 16)).Observations!.Length);
        Assert.Equal("1", view.Read(new("observations", 1, 2)).Observations![0].Note.Evidence);
        Assert.Equal("Decision 136", view.Read(new("decisions", 1)).Decisions![0].Text);
        Assert.Equal(94, view.Read(new("decisions", 2, 96)).Decisions![0].Id);
    }

    /// <summary>未执行的计划不伪装成已执行动作；逐帧查阅并明确报告淘汰和当前帧。</summary>
    [Fact]
    public void FramesStayInScopeAndPlansRemainDistinctFromExecution()
    {
        var journal = new SessionHistory(3);
        for (var i = 1; i <= 6; i++) Add(journal, i, i == 4 ? "discarded" : "executed");
        var view = journal.Snapshot([], 6);
        Assert.Equal(5, view.Index.Actions.Count);
        Assert.Empty(view.Read(new("actions", 1, Ids: [4])).Actions!);
        Assert.Equal("discarded", view.Read(new("decisions", 1, Ids: [4])).Decisions![0].Status);
        var page = view.Read(new("frames", 4, Ids: [6, 5, 4, 1]));
        Assert.Equal([6, 1], page.Missing);
        Assert.Equal([5, 4], page.Frames!.Select(f => f.Id));
        Assert.Equal(5, page.Frames![0].Jpeg[0]);
        Assert.Throws<ArgumentException>(() => view.Read(new("settings", 1)));
        Assert.Throws<ArgumentException>(() => view.Read(new("frames", -1)));
        Assert.Empty(new SessionHistory().Snapshot([], 8).Read(new("actions", 8)).Actions!);
    }

    /// <summary>口头声称的操作、未执行的切片和中断都不能伪造按键记录。</summary>
    [Fact]
    public void KeyIndexOnlyReportsCommittedInput()
    {
        var history = new SessionHistory();
        Add(history, 1, "discarded");
        Add(history, 2, "interrupted");
        history.Started(2, [new ActionSlice(0, 0, 0, ["f"])]);
        history.Commit(JsonNode.Parse("""
            {"observation_index":2,"action_status":"executed","thought":"I pressed F","action_continuity":{
              "executed_frames":[[[0,0,0],["w"]]],"extension":{"held_keys":["a"],"duration_ms":33}}}
            """)!.AsObject());
        var keys = history.Snapshot([], 4).Index.LastExecutedKeyFrame!;
        Assert.Equal(2, keys.Count);
        Assert.Equal(3, keys["w"]);
        Assert.Equal(3, keys["a"]);
        Assert.False(keys.ContainsKey("f"));
        Assert.Empty(new SessionHistory().Snapshot([], 1).Index.LastExecutedKeyFrame!);
    }

    /// <summary>切换模型时不接收旧请求的迟到结果。自适应交接采用实际切片。</summary>
    [Fact]
    public void OldRecordsAreExcludedAndActualSlicesOverridePlannedOnes()
    {
        var journal = new SessionHistory();
        journal.Capture(7, 12, [1]);
        journal.Commit(new JsonObject { ["observation_index"] = 6, ["thought"] = "old" });
        journal.Started(7, [ActionSlice.Empty]);
        journal.Commit(JsonNode.Parse("""
            {"observation_index":7,"action_status":"executed","action_continuity":{
              "executed_frames":[[[5,-3,1],["w"]]],"extension":{"held_keys":["w"],"duration_ms":15.5}}}
            """)!.AsObject());
        var view = journal.Snapshot([], 9);
        Assert.Equal(0, view.Index.Decisions.Count);
        var act = Assert.Single(view.Read(new("actions", 1)).Actions!);
        Assert.Equal(1, act.Slices.Single().Wheel);
        Assert.Equal(15.5, act.ExtensionMs);
        Assert.Equal("w", Assert.Single(act.ExtendedKeys!));
    }
}
