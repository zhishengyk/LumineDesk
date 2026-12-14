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

    /// <summary>按真实时间选择前图，忽略未完成或丢弃的操作，不穿过接管和历史断层。</summary>
    [Fact]
    public void MotionReferenceUsesAdjacentCapturesAndCompletedInputs()
    {
        var history = new SessionHistory(100);
        for (var i = 0; i < 7; i++)
        {
            var at = 10 + i * .25;
            history.Capture(i, at, [(byte)i]);
            history.Started(i, [new ActionSlice(3, -1, 0, ["a"])]);
            history.Commit(new JsonObject
            {
                ["observation_index"] = i, ["action_status"] = i == 3 ? "discarded" : "executed",
                ["action_started_at_unix"] = at, ["action_finished_at_unix"] = at + .3,
            });
        }
        var pair = Assert.IsType<MotionComparison>(history.Snapshot([], 7, 1, 11.5).Comparison);
        Assert.Equal(3, pair.Earlier.Id);
        Assert.Equal(1, pair.ElapsedSeconds);
        Assert.Equal(2, pair.CompletedBatches);
        Assert.Equal((6L, -2L), (pair.MouseDx, pair.MouseDy));
        Assert.Equal("a", Assert.Single(pair.Keys));
        Assert.Equal(6, history.Snapshot([], 7, 6, 11.5).Comparison!.Earlier.Id);
        Assert.Null(history.Snapshot([], 7, 7, 11.5).Comparison);
        Assert.Null(history.Snapshot([], 8, 1, 22).Comparison);
        Assert.Null(history.Snapshot([], 9, 1, 11.9).Comparison);
    }

    /// <summary>滚轮分方向检索，连续滚动不按长按去重，正反向不会互相抵消，丢弃批次不计入。</summary>
    [Fact]
    public void WheelDirectionAndClicksUseOnlyExecutedSlices()
    {
        var history = new SessionHistory(100);
        for (var i = 0; i < 4; i++)
        {
            var at = 10 + i * .25;
            history.Capture(i, at, [(byte)i]);
            if (i == 3) break;
            history.Started(i, [new ActionSlice(0, 0, 2, []), new ActionSlice(0, 0, i == 0 ? -3 : 1, [])]);
            history.Commit(new JsonObject
            {
                ["observation_index"] = i, ["action_status"] = i == 2 ? "discarded" : "executed",
                ["action_started_at_unix"] = at, ["action_finished_at_unix"] = at + .2,
            });
        }
        var view = history.Snapshot([], 4, 1, 10.75);
        Assert.Equal(2, view.Index.LastExecutedKeyFrame!["WheelUp"]);
        Assert.Equal(1, view.Index.LastExecutedKeyFrame["WheelDown"]);
        var pair = Assert.IsType<MotionComparison>(view.Comparison);
        Assert.Equal((5L, 3L), (pair.WheelUp, pair.WheelDown));
        Assert.Empty(pair.Keys);
        var up = view.Read(new("interactions", 2, Key: " wheelUP ")).Interactions!;
        Assert.Equal(new long?[] { 3, 2 }, up.Select(row => row.WheelClicks));
        Assert.Equal(2, up[0].BeforeFrameId);
        Assert.Equal(3, up[0].AfterFrameId);
        var down = Assert.Single(view.Read(new("interactions", 3, Key: "WheelDown")).Interactions!);
        Assert.Equal(3L, down.WheelClicks);
        Assert.Equal(1, down.BeforeFrameId);
        Assert.Equal(2, down.AfterFrameId);
    }

    /// <summary>保留和释放在历史动作中有区别，丢弃批次不伪造相邻交接。</summary>
    [Fact]
    public void TracksBreakOnlyForConfirmedReleaseBetweenAdjacentHolds()
    {
        var history = new SessionHistory(100);
        for (var i = 0; i < 5; i++)
        {
            history.Capture(i, i + 10, [3]);
            history.Started(i, [new ActionSlice(0, 0, 0, ["a"])]);
            history.Commit(new JsonObject
            {
                ["observation_index"] = i, ["action_status"] = i == 3 ? "discarded" : "executed",
                ["action_retained_keys"] = i == 0 ? new JsonArray("a") : new JsonArray(),
            });
        }
        var rows = history.Snapshot([], 6).Read(new("actions", 5)).Actions!;
        Assert.Null(rows[0].InterruptedFromPrevious);
        Assert.Equal("a", Assert.Single(rows[1].InterruptedFromPrevious!));
        Assert.Empty(rows[2].InterruptedFromPrevious!);
        Assert.Null(rows[3].InterruptedFromPrevious);
    }

    /// <summary>连续复述和前置变化不移动任务来源。原图只计一份预算，换任务和清空后释放。</summary>
    [Fact]
    public void TaskSourceSurvivesRepeatedUpdatesAndRollsOffWithTask()
    {
        var history = new SessionHistory(imageBudget: 3);
        var original = new HistoryFrame(2794, 0, [10]);
        history.Capture(2793, 0, original.Jpeg);
        history.Track(new("Visit the desk", "Journal"), default, source: original);
        history.Capture(2890, 2, [20]);
        history.Track(new(" Visit the desk ", "Inventory", "Refill"), default, source: new(2891, 2, [20]));
        Assert.Equal("Refill", history.Prerequisite);
        history.Capture(2908, 3, [30]);
        Assert.Equal(3, history.Snapshot([], 2910).Index.Frames.Count);
        history.Capture(2931, 4, [40]);
        history.Capture(2953, 5, [50]);
        Assert.Equal(2794, history.TrackedTaskFrameId);
        var view = history.Snapshot([], 2955);
        Assert.Equal([2954, 2932, 2794], view.Read(new("frames", 6)).Frames!.Select(f => f.Id));
        Assert.Same(original.Jpeg, Assert.Single(view.Read(new("frames", 1, Ids: [2794])).Frames!).Jpeg);
        history.Track(new("Exit", "Journal"), default, source: new(2954, 5, [50]));
        Assert.Equal(2954, history.TrackedTaskFrameId);
        Assert.Equal([2794], history.Snapshot([], 2955).Read(new("frames", 1, Ids: [2794])).Missing);
        history.Track(new("", "Finished"), default);
        Assert.Null(history.TrackedTaskFrameId);
        Assert.Null(history.TaskStart);
    }

    /// <summary>未到高负载时沿用原预算，接近阈值平滑缩小，完全耗尽时仍能保存本帧。</summary>
    [Theory]
    [InlineData(6400, 160)]
    [InlineData(11392, 11)]
    [InlineData(11520, 10)]
    [InlineData(11776, 8)]
    [InlineData(12800, 2)]
    [InlineData(13000, 2)]
    public void FrameBudgetTracksRemainingMemory(long load, long expected)
    {
        Assert.Equal(expected, SessionHistory.FrameBudget(11520, load, 12800, 2));
    }

    /// <summary>高负载阈值处仍能同时回看点击前后画面，当前图片不计入历史结果。</summary>
    [Fact]
    public void FrameHistoryRemainsReadableAtTheHighLoadThreshold()
    {
        const long mib = 1024 * 1024;
        const int bytes = 80 * 1024;
        var budget = SessionHistory.FrameBudget(14400 * mib, 14400 * mib, 16000 * mib, bytes);
        var history = new SessionHistory(budget);
        for (var i = 0; i < 20; i++) history.Capture(i, i * 0.2, new byte[bytes]);
        var view = history.Snapshot([], 20, 1, 3.8);
        Assert.NotNull(view.Comparison);
        Assert.Equal(19, view.Index.Frames.Count);
        var page = view.Read(new("frames", 10));
        Assert.Equal(Enumerable.Range(10, 10).Reverse(), page.Frames!.Select(f => f.Id));
    }

    /// <summary>预算很小时优先保存当前帧，丢弃不可回看的引用，仍保留目标文字。</summary>
    [Fact]
    public void LatestFrameTakesPriorityOverTaskImageWhenMemoryIsTight()
    {
        var history = new SessionHistory(imageBudget: 2);
        var original = new HistoryFrame(1, 0, [10, 20]);
        history.Capture(0, 0, original.Jpeg);
        history.Track(new("Start", "Journal"), default, source: original, evidence: "Starting point");
        history.Capture(1, 1, [30, 40]);
        Assert.Null(history.TrackedTaskFrameId);
        history.Track(new("Start", "Same"), default, source: new(2, 1, [30, 40]), evidence: "Now");
        Assert.Null(history.Snapshot([], 2, 1, 1).Comparison);
        Assert.Equal(new TaskOrigin(1, 0, "Starting point"), history.TaskStart);
        Assert.Equal("Start", history.Track(null, default));
        Assert.Equal(2, Assert.Single(history.Snapshot([], 3).Read(new("frames", 3)).Frames!).Id);
    }

    /// <summary>保留任务和前置的变更、清除与跨局重复。原编号可用于定位切换前的完整观察。</summary>
    [Fact]
    public void TaskChangesUseObservationIdsAndRespectSnapshot()
    {
        var history = new SessionHistory();
        var notes = new List<ProgressNote>();
        foreach (var (run, task, prerequisite) in new (string, string, string?)[]
        {
            ("first", "Journal", null), ("first", "Journal", null), ("first", "Journal", "Find clue"),
            ("first", "Journal", null), ("first", "Detour", ""), ("first", "", null),
            ("first", "Journal", null), ("second", "Journal", null),
        })
            notes.Add(new("", "", "", "", "", "unknown", "watching", Run: run,
                TaskUpdate: new(task, "Visible", prerequisite)));
        var view = history.Snapshot(notes, 10);
        notes.Add(new("", "", "", "", "", "", "watching", TaskUpdate: new("Late", "Visible")));
        var page = view.Read(new("task_changes", 3));
        Assert.Equal([8, 7, 6], page.Observations!.Select(x => x.Id));
        Assert.Equal([5, 3, 1], view.Read(new("task_changes", 20, page.NextBefore)).Observations!.Select(x => x.Id));
        Assert.Equal([2, 4, 9], view.Read(new("task_changes", 4, Ids: [1, 2, 4, 9])).Missing.Order());
        Assert.Equal(8, view.Read(new("observations", 30)).Observations!.Length);
    }

    /// <summary>跨局按地标及结果找过去的尝试，只从已加载的同目标快照取，保留原编号和分页。</summary>
    [Fact]
    public void FindEarlierObservationsByLandmarkAndReportedOutcome()
    {
        var history = new SessionHistory();
        var prior = new ProgressNote("Return", "At gate", "", "Walk past Tower", "", "success", "attempt", Run: "previous");
        var notes = new List<ProgressNote>
        {
            prior, prior with { Outcome = "failed" }, prior with { Attempt = "", Evidence = "tower sign" },
            prior with { Attempt = "", Evidence = "Unrelated" },
            prior with { Run = "current", Attempt = "", TaskUpdate = new("Enter tower", "Journal") },
        };
        var view = history.Snapshot(notes, 11);
        notes.Add(prior);
        var query = new HistoryRead("observations", 2, Find: " TOWER ", Outcome: "success");
        var first = view.Read(query);
        Assert.Equal([5, 3], first.Observations!.Select(e => e.Id));
        Assert.Equal(3, first.NextBefore);
        var next = view.Read(query with { Before = first.NextBefore });
        Assert.Null(next.NextBefore);
        Assert.Equal("previous", Assert.Single(next.Observations!).Note.Run);
        var exact = view.Read(query with { Count = 5, Ids = [1, 2, 3, 4, 6] });
        Assert.Equal([3, 1], exact.Observations!.Select(e => e.Id));
        Assert.Equal([2, 4, 6], exact.Missing.Order());
        Assert.Equal(2, Assert.Single(view.Read(new("observations", 5, Outcome: "failed")).Observations!).Id);
        Assert.Equal(4, view.Read(new("observations", 5, Find: "tower")).Observations!.Length);
        Assert.Empty(view.Read(query with { Find = "No match" }).Observations!);
        Assert.Throws<ArgumentException>(() => view.Read(query with { Kind = "frames" }));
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

    /// <summary>查询同局已执行的交互。按批次结束时间找后图，支持翻页、精确编号和冻结后的新增动作隔离。</summary>
    [Fact]
    public void InteractionPagesPairActualActionsWithTheirEffects()
    {
        var history = new SessionHistory(100);
        for (var id = 1; id <= 6; id++) Add(history, id, id == 3 ? "discarded" : "executed");
        var view = history.Snapshot([], 6);
        Add(history, 7);
        var query = new HistoryRead("interactions", 2, Key: " F ", AfterSeconds: .8);
        var first = view.Read(query);
        Assert.Equal([6, 5], first.Interactions!.Select(i => i.ActionId));
        Assert.Null(first.Interactions![0].BeforeFrameId);
        Assert.Null(first.Interactions[1].AfterFrameId);
        Assert.Equal(5, first.NextBefore);
        var more = view.Read(query with { Before = first.NextBefore });
        Assert.Equal([4, 2], more.Interactions!.Select(i => i.ActionId));
        Assert.Equal(4, more.Interactions![1].AfterFrameId);
        Assert.Equal(2, more.Interactions[1].BeforeFrameId);
        Assert.Equal([4, 2], more.Frames!.Select(f => f.Id));
        var direct = view.Read(new("interactions", 3, Ids: [7, 3, 1], Key: "mouse1"));
        Assert.Equal([7, 3], direct.Missing);
        Assert.Equal(2, Assert.Single(direct.Interactions!).AfterFrameId);
        Assert.Empty(view.Read(query with { Key = "not-pressed" }).Interactions!);
        Assert.Throws<ArgumentException>(() => view.Read(query with { Key = null }));
        Assert.Throws<ArgumentException>(() => view.Read(query with { AfterSeconds = -1 }));
        Assert.Throws<ArgumentException>(() => view.Read(query with { AfterSeconds = double.NaN }));
    }

    /// <summary>真实切片覆盖计划，长按续接不重复计数，释放后再按会生成新记录。暂停前后不拼接。</summary>
    [Fact]
    public void InteractionHistoryDistinguishesHoldsAndDoesNotCrossPauses()
    {
        var history = new SessionHistory(100);
        for (var i = 0; i < 5; i++)
        {
            var at = i == 4 ? 20d : i;
            history.Capture(i, at, [(byte)i]);
            history.Started(i, [new ActionSlice(0, 0, 0, ["planned"])]);
            history.Commit(new JsonObject
            {
                ["observation_index"] = i, ["action_status"] = "executed",
                ["action_started_at_unix"] = at + .1, ["action_finished_at_unix"] = at + .4,
                ["action_retained_keys"] = i == 1 ? new JsonArray() : new JsonArray("w"),
                ["action_continuity"] = new JsonObject
                {
                    ["executed_frames"] = JsonNode.Parse(i == 3
                        ? """[[[0,0,0],["w"]],[[0,0,0],[]],[[0,0,0],["w"]]]"""
                        : """[[[0,0,0],["w"]]]"""),
                },
            });
        }
        var snapshot = history.Snapshot([], 6);
        Assert.Empty(snapshot.Read(new("interactions", 10, Key: "planned")).Interactions!);
        var pressed = snapshot.Read(new("interactions", 10, Key: "w"));
        Assert.Equal([5, 4, 3, 1], pressed.Interactions!.Select(e => e.ActionId));
        Assert.Null(pressed.Interactions![0].AfterFrameId);
        Assert.Null(pressed.Interactions[0].FinishedAt);
        Assert.Equal(1, pressed.Interactions[1].HeldSlices);
        Assert.Equal(2, pressed.Interactions[2].HeldSlices);
        Assert.Equal(4, pressed.Interactions[2].LastActionId);
        Assert.Null(pressed.Interactions[2].AfterFrameId);
        Assert.Equal(3, pressed.Interactions[3].AfterFrameId);
    }

    /// <summary>跨多个批次的长按按首批编号查询，后图和延迟均以末批结束为起点。已取快照不受后续松开影响。</summary>
    [Fact]
    public void HeldInteractionUsesLastBatchForTimingAndAfterFrame()
    {
        var history = new SessionHistory(100);
        var down = new ActionSlice(0, 0, 0, ["f"]);
        for (var i = 0; i < 3; i++)
        {
            history.Capture(i, i, [(byte)i]);
            history.Started(i, i < 2 ? [down, down] : [down, ActionSlice.Empty]);
            history.Commit(new JsonObject
            {
                ["observation_index"] = i, ["action_status"] = "executed",
                ["action_started_at_unix"] = i + .1, ["action_finished_at_unix"] = i + .3,
                ["action_retained_keys"] = i < 2 ? new JsonArray("f") : new JsonArray(),
            });
        }
        history.Capture(3, 3, [3]);
        history.Capture(4, 4, [4]);
        var view = history.Snapshot([], 6);
        var query = new HistoryRead("interactions", 1, Key: "F");
        var row = Assert.Single(view.Read(query).Interactions!);
        Assert.Equal(1, row.ActionId);
        Assert.Equal(3, row.LastActionId);
        Assert.Equal(5, row.HeldSlices);
        Assert.Equal(.1, row.StartedAt);
        Assert.Equal(2.3, row.FinishedAt);
        Assert.Equal(1, row.BeforeFrameId);
        Assert.Equal(4, row.AfterFrameId);
        Assert.Equal(5, Assert.Single(view.Read(query with { Ids = [1], AfterSeconds = .8 }).Interactions!).AfterFrameId);
        Assert.Equal([2], view.Read(query with { Ids = [2] }).Missing);
    }

    /// <summary>已交接的键在快照截止时可能还未松开。后续的释放不能回填早先快照。</summary>
    [Fact]
    public void RetainedKeyDoesNotInventAReleaseAtSnapshotEnd()
    {
        var history = new SessionHistory(100);
        history.Capture(0, 1, [0]);
        history.Started(0, [new ActionSlice(0, 0, 0, ["mouse1"])]);
        history.Commit(new JsonObject
        {
            ["observation_index"] = 0, ["action_status"] = "executed",
            ["action_started_at_unix"] = 1.1, ["action_finished_at_unix"] = 1.2,
            ["action_retained_keys"] = new JsonArray("mouse1"),
        });
        history.Capture(1, 2, [1]);
        var during = history.Snapshot([], 3);
        history.Started(1, [ActionSlice.Empty]);
        history.Commit(new JsonObject
        {
            ["observation_index"] = 1, ["action_status"] = "executed",
            ["action_started_at_unix"] = 2.1, ["action_finished_at_unix"] = 2.2,
        });
        var query = new HistoryRead("interactions", 1, Key: "mouse1");
        var ongoing = Assert.Single(during.Read(query).Interactions!);
        Assert.Null(ongoing.FinishedAt);
        Assert.Null(ongoing.AfterFrameId);
        var released = Assert.Single(history.Snapshot([], 3).Read(query).Interactions!);
        Assert.Equal(1.2, released.FinishedAt);
        Assert.Equal(2, released.AfterFrameId);
    }

    /// <summary>被淘汰的操作图仍有动作编号，不得用当前滚动缓存的第一张图冒充。</summary>
    [Fact]
    public void InteractionWithEvictedFrameReportsMissingImages()
    {
        var history = new SessionHistory(2);
        for (var id = 1; id <= 5; id++) Add(history, id);
        var page = history.Snapshot([], 6).Read(new("interactions", 1, Ids: [1], Key: "f"));
        var row = Assert.Single(page.Interactions!);
        Assert.Equal(1, row.ActionId);
        Assert.Null(row.BeforeFrameId);
        Assert.Null(row.AfterFrameId);
        Assert.Empty(page.Frames!);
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
        Assert.Single(history.Snapshot([], 4).Read(new("interactions", 1, Key: "a")).Interactions!);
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
