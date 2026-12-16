using System.Text.Json.Nodes;
using LumineDesk.Core.Agent;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;
using LumineDesk.Core.Telemetry;
using LumineDesk.Core.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using LumineDesk.Core.Application;

namespace LumineDesk.Core.Tests.Agent;

/// <summary>运行循环的端到端行为（全部 Port 用假实现）。</summary>
public class AgentLoopTests
{
    /// <summary>被拦截的按下只保留在原始输出，助手历史和输入设备均看不到这次操作。</summary>
    [Fact]
    public void ClickGuard_SeparatesModelIntentFromReceipt()
    {
        using var env = new TestEnvironment(new() { BlockedClickRegions = [new(650, 450, 1000, 1000)] });
        env.Window.Pointer = (982, 650);
        var model = new FakeModelServer().Reply(FakeModelServer.DefaultReply.Replace(" W", " RB"));
        var log = new MemoryRunLog();
        CreateLoop(env, model, log, new FakeTakeover(), 1).Run();
        var record = Assert.Single(Ordered(log));
        Assert.Contains("RMB", record["action_string"]!.ToString());
        Assert.DoesNotContain("RMB", record["click_guard_frames"]!.ToString());
        Assert.DoesNotContain("down:RMB", env.Input.Events);
        var history = new SessionHistory();
        history.Capture(0, 0, [1]);
        history.Started(0, [new ActionSlice(0, 0, 0, ["RMB"])]);
        history.Commit(record);
        Assert.Null(history.LastExecuted("RMB"));
    }

    /// <summary>创建运行循环。</summary>
    private static AgentLoop CreateLoop(TestEnvironment env, FakeModelServer model, MemoryRunLog log, FakeTakeover takeover,
        int maxSteps, ContinuitySettings? continuity = null)
    {
        var options = new AgentLoopOptions
        {
            Instruction = "推进剧情",
            SystemPrompt = "system",
            MaxSteps = maxSteps,
            HandoffReleaseKeys = new HashSet<string> { "w", "a", "s", "d" },
            Continuity = continuity ?? new ContinuitySettings(),
            ActionProfile = new Dictionary<string, ActionKind> { ["w"] = ActionKind.Continuous },
        };
        var inference = new InferenceStep(model, env.Encoder, env.Clock, FrameSize.Parse("1280x720"), env.Stop);
        return new AgentLoop(options, env.Game, model, inference, log, takeover, env.Clock, env.Monitor, NullLogger.Instance);
    }

    /// <summary>按步号排序的记录。</summary>
    private static List<JsonObject> Ordered(MemoryRunLog log) => log.Records.OrderBy(entry => entry.Step).Select(entry => entry.Record).ToList();

    /// <summary>正常运行到最大步数：每步一个请求、一个已执行的动作，记录按顺序提交，结束时不留按住的键。</summary>
    [Fact]
    public void Run_ExecutesUntilMaxSteps()
    {
        using var env = new TestEnvironment();
        var model = new FakeModelServer();
        var log = new MemoryRunLog();
        CreateLoop(env, model, log, new FakeTakeover(), maxSteps: 3).Run();

        Assert.Equal(3, model.Requests.Count);
        Assert.All(model.Requests, request =>
        {
            Assert.Equal("system", request.SystemPrompt);
            Assert.NotNull(request.Jpeg);
        });
        Assert.Equal([1, 2, 3], log.Records.Select(entry => entry.Step));
        Assert.Empty(Ordered(log)[^1]["action_retained_keys"]!.AsArray());
        var records = Ordered(log);
        Assert.All(records, record =>
        {
            Assert.Equal("executed", record.GetString("action_status"));
            Assert.Equal("completed", record.GetString("inference_status"));
            Assert.NotNull(record["observation_frame_id"]);
            Assert.NotNull(record["action_started_elapsed_ms"]);
            Assert.Equal(1280, record.GetInt("processed_frame_width"));
            // 执行记录不保存图片，字段保留为 null。
            Assert.True(record.ContainsKey("processed_frame"));
            Assert.Null(record["processed_frame"]);
        });
        Assert.Equal([0, 1, 2], log.Records.Select(entry => entry.ActionIndex));
        Assert.Equal(3, env.Monitor.Actions.Count);
        Assert.Equal(env.Monitor.Records.Count, log.Records.Count);
        Assert.Empty(env.Game.ActiveKeys);
        Assert.Equal("up:w", env.Input.Events.Last(e => e.EndsWith(":w")));
    }

    /// <summary>可重试的请求错误：记录为 inference_error 并退避重试，下一次成功后继续。</summary>
    [Fact]
    public void Run_RetriesRetryableErrors()
    {
        using var env = new TestEnvironment();
        var model = new FakeModelServer().Reply(
            new ModelServerException("slot is busy", true, "HTTPError", 409), FakeModelServer.DefaultReply);
        var log = new MemoryRunLog();
        CreateLoop(env, model, log, new FakeTakeover(), maxSteps: 2).Run();

        var records = Ordered(log);
        Assert.Equal("inference_error", records[0].GetString("action_status"));
        Assert.Equal(409, records[0].GetInt("http_status"));
        Assert.Equal(0.25, records[0].GetDouble("retry_delay_seconds"));
        Assert.Equal("executed", records[1].GetString("action_status"));
        var states = env.Monitor.Statuses.Select(status => status.State).ToList();
        Assert.Contains(AgentState.RetryBackoff, states);
        Assert.Equal(AgentState.Running, states[^1]);
    }

    /// <summary>不可重试的错误立即结束运行，记录仍然写入。</summary>
    [Fact]
    public void Run_StopsOnFatalError()
    {
        using var env = new TestEnvironment();
        var model = new FakeModelServer().Reply(new ModelServerException("Model API returned an empty message", false, "RuntimeError"));
        var log = new MemoryRunLog();
        var error = Assert.Throws<SessionFailureException>(() => CreateLoop(env, model, log, new FakeTakeover(), 5).Run());
        Assert.Contains("non-retryable", error.Message);
        Assert.Equal(SessionFailureKind.ServerIncompatible, error.Kind);
        Assert.Single(log.Records);
        Assert.False(log.Records[0].Record.GetBool("retryable", defaultValue: true));
    }

    /// <summary>连续 5 次无效动作后重置服务端上下文，然后继续运行。</summary>
    [Fact]
    public void Run_ResetsContextAfterRepeatedInvalidActions()
    {
        using var env = new TestEnvironment();
        var model = new FakeModelServer().Reply("garbage", "garbage", "garbage", "garbage", "garbage", FakeModelServer.DefaultReply);
        var log = new MemoryRunLog();
        CreateLoop(env, model, log, new FakeTakeover(), maxSteps: 6).Run();

        Assert.Equal(1, model.ResetCount);
        var records = Ordered(log);
        Assert.Equal(6, records.Count);
        Assert.Equal(5, records[4].GetInt("consecutive_invalid_actions"));
        Assert.Equal("completed", records[4].GetString("context_recovery_status"));
        Assert.Single(records[4]["context_recovery_attempts"]!.AsArray());
        Assert.Equal("executed", records[5].GetString("action_status"));
        Assert.Contains(env.Monitor.Statuses, status => status.State == AgentState.ContextReset);
    }

    /// <summary>操作者停止：抛出取消异常，松开全部输入，未完成的请求记为 cancelled。</summary>
    [Fact]
    public async Task Run_StopsCleanly()
    {
        using var env = new TestEnvironment();
        var model = new FakeModelServer { Delay = TimeSpan.FromMilliseconds(50) };
        var log = new MemoryRunLog();
        var loop = CreateLoop(env, model, log, new FakeTakeover(), maxSteps: 0);
        var run = Task.Run(loop.Run);
        SpinWait.SpinUntil(() => env.Monitor.Actions.Count >= 2, TimeSpan.FromSeconds(5));
        env.Stop.Set();
        await Assert.ThrowsAsync<OperationCanceledException>(() => run);

        Assert.Empty(env.Game.ActiveKeys);
        var records = Ordered(log);
        Assert.Equal(Enumerable.Range(1, records.Count), log.Records.Select(entry => entry.Step));
        Assert.All(records, record => Assert.DoesNotContain(record.GetString("action_status"), new[] { "queued", "executing" }));
    }

    /// <summary>人手接管：暂停期间不执行动作并解除鼠标限制，恢复后重新限制并继续。</summary>
    [Fact]
    public async Task Run_PausesDuringUserTakeover()
    {
        using var env = new TestEnvironment();
        var model = new FakeModelServer();
        var log = new MemoryRunLog();
        var takeover = new FakeTakeover();
        env.Window.CursorClip = true;
        var loop = CreateLoop(env, model, log, takeover, maxSteps: 0);
        var run = Task.Run(loop.Run);

        SpinWait.SpinUntil(() => env.Monitor.Actions.Count >= 1, TimeSpan.FromSeconds(5));
        takeover.Paused = true;
        SpinWait.SpinUntil(() => env.Monitor.Statuses.Any(status => status.State == AgentState.UserTakeover), TimeSpan.FromSeconds(5));
        Thread.Sleep(150);
        var actionsWhilePaused = env.Monitor.Actions.Count;
        Assert.False(env.Window.CursorClip);
        Thread.Sleep(150);
        Assert.Equal(actionsWhilePaused, env.Monitor.Actions.Count);

        takeover.Paused = false;
        SpinWait.SpinUntil(() => env.Monitor.Actions.Count > actionsWhilePaused, TimeSpan.FromSeconds(5));
        Assert.True(env.Window.CursorClip);
        env.Stop.Set();
        await Assert.ThrowsAsync<OperationCanceledException>(() => run);
        Assert.True(env.Monitor.Actions.Count > actionsWhilePaused);
    }

    /// <summary>reasoning 模式：记录服务端返回的思考历史。</summary>
    [Fact]
    public void Run_RecordsReasoningHistory()
    {
        using var env = new TestEnvironment();
        var model = new FakeModelServer
        {
            Mode = ModelMode.Reasoning,
            ReasoningContext = () => new JsonObject
            {
                ["history_rounds"] = 1,
                ["history"] = new JsonArray(new JsonArray(
                    new JsonObject { ["role"] = "user", ["observation_index"] = 0, ["content"] = new JsonArray() },
                    new JsonObject { ["role"] = "assistant", ["content"] = "<|thought_start|>想<|thought_end|>" + FakeModelServer.DefaultReply })),
            },
        }.Reply("<|thought_start|>先往前走<|thought_end|>" + FakeModelServer.DefaultReply);
        var log = new MemoryRunLog();
        CreateLoop(env, model, log, new FakeTakeover(), maxSteps: 1).Run();

        var record = Ordered(log)[0];
        Assert.Equal("reasoning", record.GetString("mode"));
        Assert.Equal("先往前走", record.GetString("thought"));
        Assert.True(record.GetBool("reasoning_emitted"));
        Assert.Equal(1, record["reasoning_context"]!["history_rounds"]!.GetValue<int>());
        Assert.Equal("想", record["reasoning_history"]![0]!["thought"]!.GetValue<string>());
    }

    /// <summary>自适应交接模式下也能正常运行，并为每批动作写入 continuity 记录。</summary>
    [Fact]
    public void Run_AdaptiveContinuityRecordsHandoff()
    {
        using var env = new TestEnvironment();
        var model = new FakeModelServer();
        var log = new MemoryRunLog();
        CreateLoop(env, model, log, new FakeTakeover(), maxSteps: 3,
            new ContinuitySettings { Mode = ContinuityMode.Adaptive }).Run();

        var records = Ordered(log);
        Assert.Equal(3, records.Count);
        Assert.All(records, record => Assert.NotNull(record["action_continuity"]));
        Assert.Empty(env.Game.ActiveKeys);
    }
}
