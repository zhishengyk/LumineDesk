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
    private sealed class History : IAdvisorHistory
    {
        /// <inheritdoc />
        public HistoryIndex Index { get; } = new("run", new(0,null,null), new(0,null,null),
            new(0,null,null), new(1,11,11));

        /// <inheritdoc />
        public HistoryPage Read(HistoryRead request) => request is { Kind: "frames", Ids: [11] }
            ? new("frames", null, [], Frames: [new(11, 10, [1,2,3])]) : new(request.Kind, null, []);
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
            RefreshWithHold: (_,_) => throw new InvalidOperationException(), Phase: phase);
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
        Assert.Equal(15d, report.NextObservationSeconds);
        Assert.Equal(2d, tools.Finish(new() { ["nextObservationSeconds"] = 2 }).NextObservationSeconds);
        await Assert.ThrowsAsync<JsonException>(() => tools.RespondAsync(Call("send_to_lumine",
            new { message = "Intervene", evidence = "late", expected = "open" }), [], default));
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
