using LumineDesk.Core.Agent;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;
using LumineDesk.Core.Telemetry;

namespace LumineDesk.Core.Tests.Agent;

/// <summary>离线回放通用停滞、联网核对、接管和过期反馈。</summary>
public sealed class SupervisorTests
{
    /// <summary>同一房间反复尝试门把手。</summary>
    private static readonly Assessment Stuck = new("blocked", "Find the exit", "Same locked door",
        "Check the hall", "Try the other door", "Outside", "Quest Hall exit", [], "unknown");

    /// <summary>模型报告等待、进展或证据不足时，连续按相同的键也不干预。</summary>
    [Theory]
    [InlineData("waiting")]
    [InlineData("progress")]
    [InlineData("unknown")]
    public void RepeatedInputAloneDoesNotTrigger(string state)
    {
        var policy = new SupervisorPolicy();
        for (var i = 0; i < 8; i++)
        {
            var result = policy.Evaluate(Stuck with { State = state }, ["w", "w", "w", "w"], i * 5, true);
            Assert.False(result.Suggest);
            Assert.Null(result.Query);
        }
    }

    /// <summary>连续失败需要稳定的目标，提示去重，搜索有冷却时间。</summary>
    [Fact]
    public void StableFailureRequiresConfirmationAndDeduplicates()
    {
        var policy = new SupervisorPolicy();
        string[] actions = ["w", "w", "w", "w"];
        Assert.False(policy.Evaluate(Stuck, actions, 0, true).Suggest);
        Assert.False(policy.Evaluate(Stuck with { Objective = "Other" }, actions, 5, true).Suggest);
        Assert.False(policy.Evaluate(Stuck, actions, 10, true).Suggest);
        var result = policy.Evaluate(Stuck, actions, 15, true);
        Assert.False(result.Suggest);
        Assert.Equal("Quest Hall exit", result.Query);
        Assert.True(policy.Evaluate(Stuck, actions, 19, true).Suggest);
        var repeat = policy.Evaluate(Stuck, actions, 35, true);
        Assert.False(repeat.Suggest);
        Assert.Null(repeat.Query);
        var complete = Stuck with { State = "complete" };
        Assert.NotEqual("complete", policy.Evaluate(complete, actions, 40, true).Phase);
        Assert.Equal("complete", policy.Evaluate(complete, actions, 45, true).Phase);
    }

    /// <summary>同一站、同一摘要、错阶段或虚构序号均不能通过联网核对。</summary>
    [Theory]
    [InlineData("https://b.example", "Another guide", 2, false, true)]
    [InlineData("https://a.example/page", "Another guide", 2, false, false)]
    [InlineData("https://b.example", "First guide", 2, false, false)]
    [InlineData("https://b.example", "Another guide", 9, false, false)]
    [InlineData("https://b.example", "Another guide", 2, true, false)]
    public void SearchRequiresTwoIndependentMatches(string url, string text, int index, bool changed, bool valid)
    {
        var policy = new SupervisorPolicy();
        for (var i = 0; i < 3; i++)
        {
            policy.Evaluate(Stuck with { Hint = "" }, [], i * 4, true);
        }

        policy.SetSources([new("First", "https://a.example", "First guide"), new("Second", url, text)]);
        var value = Stuck with { Citations = [1, index], Objective = changed ? "Second room" : Stuck.Objective };
        var result = policy.Evaluate(value, [], 19, true);
        Assert.Equal(valid, result.Suggest);
        Assert.Equal(valid ? 2 : 0, result.References?.Length ?? 0);
    }

    /// <summary>禁止将疑似账号、密钥或私有 URL 用作检索词。</summary>
    [Theory]
    [InlineData("UID 123456789")]
    [InlineData("https://private.example/")]
    [InlineData("player@example.com")]
    [InlineData("token example")]
    public void PrivateQueryDoesNotLeaveClient(string query)
    {
        var policy = new SupervisorPolicy();
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(policy.Evaluate(Stuck with { Query = query }, [], i * 5, true).Query);
        }
    }

    /// <summary>确保只在下一张匹配且未过期的帧附带一次提示，并区分回执与结果。</summary>
    [Theory]
    [InlineData(0, 1, true, true)]
    [InlineData(255, 1, true, false)]
    [InlineData(0, 20, true, false)]
    [InlineData(0, 1, false, false)]
    public async Task HintIsBoundToFrameAndServer(int signature, int elapsed, bool append, bool accepted)
    {
        var fake = new Replay();
        var worker = new SupervisorWorker(fake.Context(append), fake.Options);
        try
        {
            for (var i = 1; i <= 3; i++)
            {
                await WaitUntil(() => worker.NeedsFrame);
                worker.Offer([(byte)i], [0]);
                await WaitUntil(() => Volatile.Read(ref fake.Saves) >= i);
            }

            fake.Now = elapsed;
            var hint = worker.Offer([4], [signature]);
            Assert.Equal(accepted, hint is not null);
            if (hint is not null)
            {
                Assert.True(hint.Replan);
                Assert.Equal(0, worker.Status.Delivered);
                worker.Acknowledge(hint);
                worker.Acknowledge(hint);
                Assert.Equal(1, worker.Status.Delivered);
            }

            Assert.Null(worker.Offer([5], [signature]));
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>未启用不读记忆、不计算签名。阻塞中的模型不会阻止新帧，接管或关闭后迟到结果无效。</summary>
    [Theory]
    [InlineData(AgentState.UserTakeover)]
    [InlineData(AgentState.FocusLost)]
    [InlineData(AgentState.ContextReset)]
    [InlineData(AgentState.Stopped)]
    public async Task CancelDropsLateRepliesAndSkipsDisabledCapture(AgentState reason)
    {
        var fake = new Replay { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var session = new SupervisorSession(fake.Context(true), new());
        session.OnStatus(new(AgentState.Running));
        session.Observe(fake, fake, [0]);
        Assert.Equal(0, fake.Signatures);
        Assert.Equal(0, fake.Loads);
        session.Configure(fake.Options);
        session.Observe(fake, fake, [1]);
        await WaitUntil(() => Volatile.Read(ref fake.Calls) == 1);
        for (var i = 0; i < 200; i++)
        {
            Assert.Null(session.Observe(fake, fake, [2]));
        }

        Assert.Equal(1, fake.Calls);
        Assert.Equal(1, fake.Signatures);
        if (reason == AgentState.Stopped)
        {
            session.Configure(new());
        }
        else
        {
            session.OnStatus(new(reason));
        }

        Assert.True(fake.LastToken.IsCancellationRequested);
        fake.Gate.SetResult();
        await fake.Returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("idle", session.Status.Phase);
        Assert.Equal(0, fake.Saves);
    }

    /// <summary>一百次相似画面也不能挤掉此前已验证的成功尝试。</summary>
    [Fact]
    public void HistoryRetainsVerifiedAttemptsAndLastViews()
    {
        var history = new List<ProgressNote> { new("Room", "", "", "Open door", "Outside", "pending", "attempt") };
        SupervisorWorker.Remember(history, Stuck with { Outcome = "success", Evidence = "Outside" }, "progress");
        for (var i = 0; i < 100; i++)
        {
            SupervisorWorker.Remember(history, Stuck with { Evidence = $"Position {i}" }, "progress");
        }

        Assert.Equal("success", history[0].Outcome);
        Assert.Equal("Outside", history[0].Evidence);
        Assert.Equal("Position 98", history[^2].Evidence);
        Assert.Equal("Position 99", history[^1].Evidence);
        Assert.InRange(history.Count, 3, 12);
    }

    /// <summary>等待后台条件，避免依赖机器运行速度。</summary>
    private static async Task WaitUntil(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!ready()) await Task.Delay(5, deadline.Token);
    }

    /// <summary>随测试驱动的观察器、记忆与时钟；故意模拟无法立即取消的上游。</summary>
    private sealed class Replay : IAdvisorModel, IGuideSearch, ITaskMemory, IClock, IFrameLease, IFrameEncoder
    {
        /// <summary>观察器配置。</summary>
        internal SupervisorSettings Options { get; } = new() { Enabled = true, BaseUrl = "https://example.com/v1", Model = "test" };
        /// <summary>可选的阻塞门。</summary>
        internal TaskCompletionSource? Gate;
        /// <summary>迟到响应返回的通知。</summary>
        internal TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>外部调用令牌。</summary>
        internal CancellationToken LastToken;
        /// <summary>观察、签名和持久化调用统计。</summary>
        internal int Calls, Signatures, Loads, Saves;
        /// <summary>创建与生产环境相同、采样间隔缩短的上下文。</summary>
        internal SupervisorContext Context(bool append) => new(this, this, this, this, "sample", "goal", append, append, default, 1);
        /// <inheritdoc />
        public async Task<Assessment> AssessAsync(SupervisorSettings settings, AdvisorInput input, CancellationToken token)
        {
            LastToken = token;
            Interlocked.Increment(ref Calls);
            if (Gate is not null) await Gate.Task;
            Returned.TrySetResult();
            return Stuck;
        }
        /// <inheritdoc />
        public Task<bool> ProbeAsync(SupervisorSettings options, CancellationToken token) => throw new NotSupportedException();
        /// <inheritdoc />
        public Task<GuideSource[]> FindAsync(SupervisorSettings options, string query, CancellationToken token) => throw new NotSupportedException();
        /// <inheritdoc />
        public ProgressNote[] Load(string scope) { Interlocked.Increment(ref Loads); return []; }
        /// <inheritdoc />
        public void Save(string scope, ProgressNote[] notes, CancellationToken token) => Interlocked.Increment(ref Saves);
        /// <inheritdoc />
        public double Now { get; set; }
        /// <inheritdoc />
        public double UnixNow => Now;
        /// <inheritdoc />
        public long FrameId => 1;
        /// <inheritdoc />
        public double CapturedAt => Now;
        /// <inheritdoc />
        public double CapturedAtUnix => Now;
        /// <inheritdoc />
        public int Width => 1280;
        /// <inheritdoc />
        public int Height => 720;
        /// <inheritdoc />
        public void Dispose() { }
        /// <inheritdoc />
        public EncodedFrame Encode(IFrameLease frame, FrameSize target) => throw new NotSupportedException();
        /// <inheritdoc />
        public int[] ComputeSignature(IFrameLease frame) { Signatures++; return [0]; }
    }
}
