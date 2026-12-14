using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Infrastructure.Advisor;

namespace LumineDesk.Infrastructure.Tests.ModelServer;

/// <summary>对同一模型在巡查、诊断和验证期间实际能读到的画面和可调用的工具做回归检查。</summary>
public sealed class AdvisorCycleTests
{
    /// <summary>带有一张确切原图的只读运行。</summary>
    private sealed class History(ExecutedBatch[]? actions = null) : IAdvisorHistory
    {
        /// <inheritdoc />
        public HistoryIndex Index { get; } = new("run", new(actions?.Length ?? 0, actions?.Last().Id, actions?.First().Id), new(0,null,null),
            new(0,null,null), new(1,11,11));

        /// <inheritdoc />
        public HistoryPage Read(HistoryRead request) => request switch
        {
            { Kind: "frames", Ids: [11] } => new("frames", null, [], Frames: [new(11, 10, [1,2,3])]),
            { Kind: "frames", Ids: [53] } => new("frames", null, [], Frames: [new(53, 18, [10,11,12])]),
            { Kind: "frames", Ids: [5] } => new("frames", null, [], Frames: [new(5, 5, [7,8,9])]),
            { Kind: "actions" } => new("actions", null, [], Actions: actions),
            _ => new(request.Kind, null, []),
        };
    }

    /// <summary>构造带旧推断和真实画面索引的独立会话。</summary>
    private static AdvisorTools Tools(AdvisorPhase phase, bool canAppend = true)
    {
        var history = new History();
        var input = new AdvisorInput("Game", "cross the river", [4,5,6], history, FrameId: 96, At: 25,
            TrackedTask: "Find the boat", CanAppend: canAppend,
            PreviousObservation: new("", "STALE-EVIDENCE", "", "", "", "", "blocked", 10, 11, "run"),
            LastDelivery: phase == AdvisorPhase.Verify
                ? new("", "", "", "Pull lever", "Bridge rises", "pending", "attempt", 10, 11, "run") : null,
            StepDeliveries: phase == AdvisorPhase.Verify ? 1 : 0,
            TaskStart: new(1, 1, "STALE-ORIGIN", "STALE-CHANGE"), StepMemory: "STALE-PLAN",
            SessionMemory: "STALE-SESSION", PreviousTask: new("Find the dock", "run", 3),
            WorkingNotes: [new("note", "hypothesis", "STALE-NOTE", "Step", 8)],
            Refresh: _ => Task.FromResult(new AdvisorView([9], 97, 26, history)),
            RefreshWithHold: (_,_) => throw new InvalidOperationException(), Phase: phase,
            ClosestEarlierView: new(2, 5, 20, 8, "STALE-SIMILAR", null, null, null, null),
            ReportedStall: new(10, 9, "Repeated lever pulls without a raised bridge"));
        return new(new SupervisorSettings { Enabled = true, AllowTimedWait = true }, input);
    }

    /// <summary>模拟一次单独的模型工具调用。</summary>
    private static JsonArray Call(string name, object args) => new(new JsonObject
    {
        ["id"] = "call",
        ["function"] = new JsonObject { ["name"] = name, ["arguments"] = JsonSerializer.Serialize(args) },
    });

    /// <summary>巡查只允许读历史和刷新，不允许暂停、交接、改笔记或发起检索。</summary>
    [Fact]
    public async Task WatchingCannotIntervene()
    {
        var tools = Tools(AdvisorPhase.Watch);
        var schemas = tools.Schemas().ToArray();
        Assert.Equal(["read_history", "read_context", "current_frame", "record_observation"],
            schemas.Select(n => n["function"]!["name"]!.GetValue<string>()).ToArray());
        Assert.DoesNotContain("holdSeconds", JsonSerializer.Serialize(schemas));
        var report = tools.Finish(new() { ["state"] = "waiting", ["reviewOnInput"] = new JsonObject() }, observe: true);
        Assert.Null(report.ReviewOnInput);
        Assert.Empty(report.Hint);
        Assert.False(report.RequestDiagnosis);
        var payload = JsonSerializer.Serialize(tools.CycleMessages(), AdvisorTools.Json);
        Assert.Contains("BwgJ", payload);
        Assert.DoesNotContain("Repeated lever pulls", payload);
        Assert.Equal(15d, report.NextObservationSeconds);
        Assert.Equal(2d, tools.Finish(new() { ["nextObservationSeconds"] = 2 }).NextObservationSeconds);
        await Assert.ThrowsAsync<JsonException>(() => tools.RespondAsync(Call("send_to_lumine",
            new { message = "Intervene", evidence = "late", expected = "open" }), [], default));
    }

    /// <summary>一次明确的画面要求成为待验证目标，助手后续核对时原始依据不被移动或其他观察替换。</summary>
    [Fact]
    public async Task PendingGoalKeepsOriginalEvidenceUntilExplicitlyReplaced()
    {
        var watch = Tools(AdvisorPhase.Watch);
        var set = await watch.RespondAsync(Call("record_observation", new
        {
            state = "waiting", evidence = "On-screen prompt",
            pendingGoal = new { action = "set", objective = "Choose destination", expected = "Route active", actual = "Menu closed" },
        }), [], default);
        var goal = new PendingGoal("Choose destination", 96, "On-screen prompt", "Route active", 96, "Menu closed");
        Assert.Equal(goal, set!.GoalUpdate);
        Assert.False(set.RequestDiagnosis);
        Assert.Empty(set.Hint);
        var next = new AdvisorTools(new(), new("Game", "goal", [7], FrameId: 127,
            TrackedTask: "Another step", Phase: AdvisorPhase.Watch, PendingGoal: goal));
        Assert.Null(next.Finish(new() { ["state"] = "waiting" }, observe: true).GoalUpdate);
        var changed = await next.RespondAsync(Call("record_observation", new
        {
            state = "blocked", evidence = "Only moved", pendingGoal = new { action = "update", actual = "Still no route" },
        }), [], default);
        Assert.Equal(goal with { Actual = "Still no route", CheckedFrameId = 127 }, changed!.GoalUpdate);
        Assert.True(changed.RequestDiagnosis);
        Assert.Empty(changed.Hint);
        var replaced = await next.RespondAsync(Call("record_observation", new
        {
            state = "waiting", evidence = "New prompt",
            pendingGoal = new { action = "replace", objective = "Find ferryman", expected = "Boat arrives", actual = "Empty dock" },
        }), [], default);
        Assert.Equal(new PendingGoal("Find ferryman", 127, "New prompt", "Boat arrives", 127, "Empty dock"),
            replaced!.GoalUpdate);
    }

    /// <summary>核对目标贯穿巡查、诊断、验证和刷新。关闭目标不会让任何阶段自动请求诊断。</summary>
    [Theory]
    [InlineData(AdvisorPhase.Watch, "complete", "completed")]
    [InlineData(AdvisorPhase.Diagnose, "dismiss", "obsolete")]
    [InlineData(AdvisorPhase.Verify, "complete", "completed")]
    public async Task PendingGoalCanBeResolvedInEachPhase(AdvisorPhase phase, string action, string status)
    {
        var history = new History([new(12, 12, 13, [new(0, 0, 0, ["z"])])]);
        var prior = new PendingGoal("Visit dock", 11, "A sign", "At dock", 11, "Still walking");
        var input = new AdvisorInput("Game", "goal", [1], history, FrameId: 17, At: 17, PendingGoal: prior,
            Phase: phase, Refresh: _ => Task.FromResult(new AdvisorView([2], 18, 18, history)));
        var tools = new AdvisorTools(new(), input);
        var schemas = tools.Schemas().ToArray();
        var report = schemas.Single(n => n["function"]!["name"]!.ToString() == "record_observation");
        Assert.Contains("pendingGoal", report.ToJsonString());
        var messages = tools.CycleMessages();
        await tools.RespondAsync(Call("current_frame", new { }), messages, default);
        foreach (var message in new[] { messages[1], messages[^1] })
        {
            var body = JsonSerializer.Serialize(message, AdvisorTools.Json);
            Assert.Contains("Still walking", body);
            Assert.Contains("sincePending", body);
        }
        var done = await tools.RespondAsync(Call("record_observation", new
        {
            state = "waiting", outcome = "unknown", evidence = "Updated", pendingGoal = new { action, actual = "Arrived" },
        }), messages, default);
        Assert.Equal(prior with { Actual = "Arrived", CheckedFrameId = 18, Status = status }, done!.GoalUpdate);
        Assert.False(done.RequestDiagnosis);
        Assert.Empty(done.Hint);
    }

    /// <summary>只有通过有效报告工具才能维护目标，独立模式、未展示的帧和不完整报告均不写入。</summary>
    [Fact]
    public async Task GoalEditsPreserveToolBoundaries()
    {
        var args = new JsonObject
        {
            ["evidence"] = "Dock", ["pendingGoal"] = new JsonObject
            {
                ["action"] = "set", ["objective"] = "Leave", ["actual"] = "On shore", ["expected"] = "Sailing",
            },
        };
        var watch = Tools(AdvisorPhase.Watch);
        Assert.Null(watch.Finish(args).GoalUpdate);
        var single = Tools(AdvisorPhase.Standalone);
        Assert.Null(single.Finish(args, observe: true).GoalUpdate);
        Assert.DoesNotContain("pendingGoal", JsonSerializer.Serialize(single.Schemas()));
        args["pendingGoal"]!["sourceFrameId"] = 999;
        Assert.Throws<ArgumentException>(() => watch.Finish(args, observe: true));
        args["pendingGoal"]!["sourceFrameId"] = 11;
        Assert.Equal(11, watch.Finish(args, observe: true).GoalUpdate?.SourceFrameId);
        args["pendingGoal"]!["expected"] = "";
        Assert.Throws<ArgumentException>(() => watch.Finish(args, observe: true));
        var diagnose = Tools(AdvisorPhase.Diagnose);
        var sent = await diagnose.RespondAsync(Call("send_to_lumine", new
        {
            message = "Go to dock", evidence = "Bridge raised", expected = "Reach dock",
            pendingGoal = new { action = "set", objective = "Board ship", actual = "On bridge", expected = "On ship" },
        }), [], default);
        Assert.Equal("Go to dock", sent!.Hint);
        Assert.Equal("Reach dock", sent.Expected);
        Assert.Equal("On ship", sent.GoalUpdate!.Expected);
    }

    /// <summary>步骤换掉后仍统计从提示出现以来的已完成输入，排除提示前的长按和晚到批次。</summary>
    [Fact]
    public void PendingInputsSpanStepsWithoutChangingTheCurrentStepCounts()
    {
        var history = new History([
            new(8, 8, 10, [new(0, 0, 0, ["late"])]),
            new(7, 7, null, [new(0, 0, 0, ["unconfirmed"])]),
            new(6, 6, 6.5, [new(0, 0, 0, ["b"])]),
            new(5, 5, 5.5, [new(0, 0, 0, ["a"])]),
            new(4, 4, 4.5, [new(0, 0, 0, ["c"])], RetainedKeys: ["c"]),
            new(3, 3, 3.5, [new(0, 0, 0, ["c"])], RetainedKeys: ["c"]),
        ]);
        var input = new AdvisorInput("Game", "goal", [1], history, FrameId: 9, At: 9, TaskStart: new(6, 6, ""),
            PendingGoal: new("Open", 4, "Prompt", "Dialog", 5, "Moving"));
        var row = JsonSerializer.SerializeToNode(InputOverview.Collect(input), AdvisorTools.Json)!;
        Assert.Equal(1, row["batches"]!.GetValue<int>());
        Assert.Null(row["keyDowns"]!["a"]);
        var pending = row["sincePending"]!;
        Assert.Equal(3, pending["batches"]!.GetValue<int>());
        Assert.Equal(["a","b"], pending["keyDowns"]!.AsObject().Select(p => p.Key).Order().ToArray());
    }

    /// <summary>送达状态保留在最初和刷新的画面上。已丢弃方案不会变成核验对象。</summary>
    [Theory]
    [InlineData("notSent")]
    [InlineData("unconfirmed")]
    public async Task HandoffStatusSurvivesIndependentObservationAndRefresh(string status)
    {
        var history = new History();
        var input = new AdvisorInput("Game", "goal", [4], history, FrameId: 19,
            PreviousObservation: new("", "", "STALE-INSTRUCTION", "", "", "", "undelivered", 9, 12, "run"),
            Refresh: _ => Task.FromResult(new AdvisorView([5], 20, 26, history)), Phase: AdvisorPhase.Watch,
            LastHandoff: new("A", 8, 12, status, "No receipt"));
        var tools = new AdvisorTools(new(), input);
        var messages = tools.CycleMessages();
        var initial = JsonSerializer.Serialize(messages, AdvisorTools.Json);
        Assert.Contains(status, initial);
        Assert.DoesNotContain("STALE-INSTRUCTION", initial);
        Assert.DoesNotContain("completedBatches", initial);
        await tools.RespondAsync(Call("current_frame", new { }), messages, default);
        Assert.Contains(status, JsonSerializer.Serialize(messages[^1], AdvisorTools.Json));
        Assert.Empty(tools.Finish(new() { ["state"] = "waiting" }, observe: true).Hint);
    }

    /// <summary>观察需要现场依据。复查还须判定失败，未知结果继续核验。</summary>
    [Theory]
    [InlineData(AdvisorPhase.Watch, "blocked", "", "unknown", false)]
    [InlineData(AdvisorPhase.Watch, "blocked", "wall", "unknown", true)]
    [InlineData(AdvisorPhase.Verify, "blocked", "wall", "unknown", false)]
    [InlineData(AdvisorPhase.Verify, "blocked", "wall", "failed", true)]
    [InlineData(AdvisorPhase.Verify, "waiting", "moving", "success", false)]
    [InlineData(AdvisorPhase.Diagnose, "blocked", "wall", "unknown", false)]
    public void DiagnosisRequiresEvidence(AdvisorPhase phase, string state, string evidence, string outcome, bool requested)
    {
        var tools = Tools(phase);
        var result = tools.Finish(new() { ["state"] = state, ["evidence"] = evidence, ["outcome"] = outcome }, observe: true);
        Assert.Equal(requested, result.RequestDiagnosis);
        Assert.Empty(result.Hint);
        if (phase != AdvisorPhase.Verify) return;
        Assert.Equal(outcome, result.Outcome);
        Assert.DoesNotContain(tools.Schemas(), n => n["function"]!["name"]!.ToString() == "send_to_lumine");
        var payload = JsonSerializer.Serialize(tools.CycleMessages(), AdvisorTools.Json);
        Assert.Contains("Pull lever", payload);
        Assert.Contains("Bridge rises", payload);
        Assert.Contains("completedBatches", payload);
        Assert.Contains("Repeated lever pulls", payload);
        Assert.DoesNotContain("BwgJ", payload);
        Assert.Contains("CgsM", payload);
        Assert.True(payload.IndexOf("AQID", StringComparison.Ordinal) < payload.IndexOf("CgsM", StringComparison.Ordinal));
        Assert.True(payload.IndexOf("CgsM", StringComparison.Ordinal) < payload.IndexOf("BAUG", StringComparison.Ordinal));
    }

    /// <summary>初始和刷新都无旧结论，按需读取能取回原始来源和记忆。两幅现场图按时间排列。</summary>
    [Fact]
    public async Task DiagnosisSeparatesHistoryFromLiveViews()
    {
        var tools = Tools(AdvisorPhase.Diagnose);
        var messages = tools.CycleMessages();
        var payload = JsonSerializer.Serialize(messages, AdvisorTools.Json);
        Assert.Contains("cross the river", payload);
        Assert.Contains("Find the boat", payload);
        Assert.Contains("Find the dock", payload);
        Assert.Contains("Repeated lever pulls", payload);
        Assert.Contains("AQID", payload);
        Assert.True(payload.IndexOf("AQID", StringComparison.Ordinal) < payload.IndexOf("BAUG", StringComparison.Ordinal));
        await tools.RespondAsync(Call("current_frame", new { }), messages, default);
        Assert.DoesNotContain("STALE-", JsonSerializer.Serialize(messages, AdvisorTools.Json));
        foreach (var part in new[] { "origin", "notes", "attempts" })
            await tools.RespondAsync(Call("read_context", new { part }), messages, default);
        payload = JsonSerializer.Serialize(messages, AdvisorTools.Json);
        Assert.Contains("STALE-ORIGIN", payload);
        Assert.Contains("STALE-PLAN", payload);
        Assert.Contains("STALE-EVIDENCE", payload);
    }

    /// <summary>长按跨批次不中断，同批次松开重按，滚轮正反向和取图后才完成的批次分别处理。</summary>
    [Fact]
    public void SummarizeOnlyCompletedPressesAcrossThreeViews()
    {
        var history = new History([
            new(7, 7, 8, [new(0,0,0,["late"])]),
            new(6, 6, null, [new(0,0,0,["pending"])]),
            new(5, 5, 5.5, [new(0,0,0,["a"]), new(0,0,-1,[]), new(0,0,0,["a"])]),
            new(4, 4, 4.5, [new(0,0,0,["a"])], RetainedKeys: ["a"]),
            new(3, 3, 3.5, [new(0,0,2,["a"])], RetainedKeys: ["a"]),
            new(2, 2, 2.5, [new(0,0,0,["a"])], RetainedKeys: ["a"]),
            new(1, 1, 1.5, [new(0,0,0,["other"])]),
        ]);
        var input = new AdvisorInput("Game", "goal", [1], history, FrameId: 8, At: 7.5,
            TaskStart: new(2, 2, ""), PreviousObservation: new("", "", "", "", "", "", "", 4, 4, "run"),
            ClosestEarlierView: new(1, 3, 4.5, 4, "", null, null, null, null));
        var row = JsonSerializer.SerializeToNode(InputOverview.Collect(input), AdvisorTools.Json)!;
        Assert.Equal(4, row["batches"]!.GetValue<int>());
        Assert.Equal(2, row["keyDowns"]!["a"]!.GetValue<long>());
        Assert.Equal(1, row["sincePrevious"]!["a"]!.GetValue<long>());
        Assert.Equal(2, row["sinceSimilar"]!["WheelUp"]!.GetValue<long>());
        Assert.Null(row["sincePrevious"]!["WheelUp"]);
        Assert.Equal(1, row["sincePrevious"]!["WheelDown"]!.GetValue<long>());
        foreach (var key in new[] { "late", "pending", "other" }) Assert.Null(row["keyDowns"]![key]);
    }

    /// <summary>缺少预期或依据时保持本轮工具对话，只有完整交接才能产生游戏建议。</summary>
    [Fact]
    public async Task AdviceRequiresLiveEvidenceAndVisibleResult()
    {
        var tools = Tools(AdvisorPhase.Diagnose);
        var messages = tools.CycleMessages();
        Assert.Null(await tools.RespondAsync(Call("send_to_lumine", new { message = "Pull", evidence = "lever" }), messages, default));
        Assert.Null(await tools.RespondAsync(Call("send_to_lumine", new { message = "Pull", expected = "open" }), messages, default));
        var sent = await tools.RespondAsync(Call("send_to_lumine",
            new { message = "Pull", evidence = "lever", expected = "open" }), messages, default);
        Assert.Equal("Pull", sent?.Hint);
        Assert.Equal("open", sent?.Expected);
        Assert.DoesNotContain(Tools(AdvisorPhase.Diagnose, false).Schemas(),
            n => n["function"]!["name"]!.ToString() == "send_to_lumine");
    }
}
