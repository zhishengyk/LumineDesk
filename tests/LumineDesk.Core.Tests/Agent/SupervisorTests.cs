using LumineDesk.Core.Agent;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;
using LumineDesk.Core.Telemetry;
using LumineDesk.Core.Tests.Fakes;

namespace LumineDesk.Core.Tests.Agent;

/// <summary>离线回放通用停滞、联网核对、接管和过期反馈。</summary>
public sealed class SupervisorTests
{
    /// <summary>新会话先核对已接取任务，只能建议；没有旧任务时立即放行。接管后不会再次触发。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ColdStartReviewsAnUnfinishedTaskOnce(bool unfinished)
    {
        var prior = new TaskFocus(unfinished ? "advance" : "complete", "Tower", "Open the door",
            "Reach top", "Journal", "old", 12);
        var fake = new Replay
        {
            Gate = new(TaskCreationOptions.RunContinuationsAsynchronously), CancelGate = true,
            Saved = [new("", "", "", "", "", "", "progress", Run: "old", FocusUpdate: prior)],
            Answer = Stuck with { Hint = "", NextObservationSeconds = 0 }
        };
        fake.Options.AllowTimedWait = fake.Options.AllowIntervention = true;
        var worker = new SupervisorWorker(fake.Context(true) with { CheckResume = true }, fake.Options);
        try
        {
            worker.Offer([1], [0], 1);
            await WaitUntil(() => fake.Calls == 1);
            Assert.Equal(unfinished, worker.WaitRemainingSeconds > 0);
            Assert.Equal(unfinished, fake.LastInput!.Resuming);
            Assert.Null(fake.LastInput.Intervene);
            fake.Gate.SetResult();
            await WaitUntil(() => worker.NeedsFrame);
            Assert.Equal(0, worker.WaitRemainingSeconds);
            worker.Offer([2], [0], 2);
            await WaitUntil(() => fake.Calls == 2);
            Assert.False(fake.LastInput!.Resuming);
            Assert.Equal(AdvisorPhase.Watch, fake.LastInput.Phase);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>短操作只能是授权动作，结尾强制松键，转向总量与指定量一致。</summary>
    [Fact]
    public void BoundedGameStepsReleaseAndRejectOtherInput()
    {
        var turn = SupervisorWorker.Slices(new("look", Dx: -301, Dy: 34));
        Assert.Equal(-301, turn.Sum(s => s.Dx));
        Assert.Equal(34, turn.Sum(s => s.Dy));
        Assert.Equal(ActionSlice.Empty, SupervisorWorker.Slices(new("f"))[^1]);
        Assert.Equal(-1, SupervisorWorker.Slices(new("scroll", -1)).Sum(s => s.Wheel));
        Assert.Equal(31, SupervisorWorker.Slices(new("w", 1000)).Length);
        Assert.Equal(106, SupervisorWorker.Slices(new("d", 3500)).Length);
        var jump = SupervisorWorker.Slices(new("jump_forward"));
        Assert.Equal(2, jump.Count(s => s.Keys.Contains("space")));
        Assert.All(jump[..^1], s => Assert.Contains("w", s.Keys));
        Assert.Equal(ActionSlice.Empty, jump[^1]);
        Assert.Equal("v", Assert.Single(SupervisorWorker.Slices(new("v"))[0].Keys));
        var taps = SupervisorWorker.Slices(new("double_space"));
        Assert.Equal([0, 1, 8, 9], Enumerable.Range(0, taps.Length).Where(i => taps[i].Keys.Contains("space")));
        Assert.Equal(ActionSlice.Empty, taps[^1]);
        Assert.Throws<ArgumentException>(() => SupervisorWorker.Slices(new("double_space", 3)));
        Assert.Equal(ActionSlice.Empty, Assert.Single(SupervisorWorker.Slices(new("point", Dx: 600, Dy: 700))));
        Assert.Equal("j", Assert.Single(SupervisorWorker.Slices(new("j"))[0].Keys));
        Assert.Throws<ArgumentException>(() => SupervisorWorker.Slices(new("point", Dx: 1000, Dy: 20)));
        Assert.Throws<ArgumentException>(() => SupervisorWorker.Slices(new("click")));
        foreach (var bad in new GameStep[] { new("alt"), new("LMB"), new("f", 300), new("w", 3501),
                     new("look", Dx: int.MinValue), new("scroll", 10), new("a", 110, 3) })
            Assert.Throws<ArgumentException>(() => SupervisorWorker.Slices(bad));
    }

    /// <summary>拖动复用一次性定位，校验两端，位移在输入基准下无累积舍入误差。</summary>
    [Fact]
    public void MapDragRequiresTwoValidPositionsAndReleases()
    {
        var start = new GameStep("point", Dx: 200, Dy: 800);
        var end = new GameStep("drag", Dx: 700, Dy: 300);
        var actions = SupervisorWorker.Drag(start, end);
        Assert.Equal(960, actions.Sum(a => a.Dx));
        Assert.Equal(-540, actions.Sum(a => a.Dy));
        Assert.Equal(ActionSlice.Empty, actions[^1]);
        Assert.All(actions[..^1], a => Assert.Equal("LMB", Assert.Single(a.Keys)));
        Assert.Throws<ArgumentException>(() => SupervisorWorker.Drag(start, end with { Dx = 1000 }));
        Assert.Throws<ArgumentException>(() => SupervisorWorker.Drag(start, start with { Op = "drag" }));
        Assert.Throws<ArgumentException>(() => SupervisorWorker.Drag(start with { Op = "click" }, end));
    }

    /// <summary>右拖只按右键，Tab 只短按一次，两者均须单独核验，不能混入连续动作。</summary>
    [Fact]
    public void RightDragAndTabRequireIndependentInspection()
    {
        var start = new GameStep("point", Dx: 730, Dy: 400);
        var end = new GameStep("right_drag", Dx: 320, Dy: 510);
        var turn = SupervisorWorker.Drag(start, end);
        Assert.All(turn[..^1], slice => Assert.Equal("RMB", Assert.Single(slice.Keys)));
        Assert.Equal(-787, turn.Sum(slice => slice.Dx));
        Assert.Equal(118, turn.Sum(slice => slice.Dy));
        Assert.Equal(ActionSlice.Empty, turn[^1]);
        Assert.Throws<ArgumentException>(() => SupervisorWorker.Drag(start, start with { Op = "right_drag" }));
        Assert.Throws<ArgumentException>(() => SupervisorWorker.Drag(start, end with { Dy = 1000 }));
        var tab = SupervisorWorker.Slices(new("tab"));
        Assert.Equal(3, tab.Length);
        Assert.All(tab[..^1], slice => Assert.Equal("tab", Assert.Single(slice.Keys)));
        Assert.Equal(ActionSlice.Empty, tab[^1]);
        Assert.Throws<ArgumentException>(() => SupervisorWorker.Slices(new("tab", 54)));
        foreach (var op in new GameStep[] { end, new("tab") })
            Assert.Throws<ArgumentException>(() => SupervisorWorker.Slices(new("burst") { Actions = [op] }));
    }

    /// <summary>同一个输入批次完成转向、前进、起跳和两次按键，不存在模型往返。</summary>
    [Fact]
    public void BurstRunsInOrderWithLocalTimingAndReleases()
    {
        var sequence = new GameStep("burst") { Actions = [new("look", Dx: -125, Dy: 43),
            new("w", 500), new("jump_forward"), new("delay", 200), new("double_space")] };
        var slices = SupervisorWorker.Slices(sequence);
        Assert.Equal(7 + 16 + 31 + 6 + 11, slices.Length);
        Assert.Equal(-125, slices.Sum(s => s.Dx));
        Assert.Equal(43, slices.Sum(s => s.Dy));
        Assert.Equal("w", Assert.Single(slices[7].Keys));
        Assert.Equal(["w", "space"], slices[27].Keys);
        Assert.All(slices[54..60], s => Assert.Empty(s.Keys));
        Assert.Equal("space", Assert.Single(slices[60].Keys));
        Assert.Equal("space", Assert.Single(slices[68].Keys));
        Assert.Equal(ActionSlice.Empty, slices[^1]);
        Assert.Equal(106, SupervisorWorker.Slices(sequence with { Actions = [new("s", 3500)] }).Length);
    }

    /// <summary>不能用短动作绕开界面、指针、整体时长和单层动作约束。</summary>
    [Fact]
    public void BurstRejectsWholeInvalidSequence()
    {
        var sequence = new GameStep("burst");
        foreach (var bad in new GameStep[][] {
            [], [new("w", 0)], [new("delay", 1), new("v")], [new("v"), new("delay", 1)],
            [new("d", 2000), new("w", 1500)], [new("look", Dx: 901)], [new("look", Dy: -451)],
            [new("space"), new("point", Dx: 500, Dy: 500)], [new("v"), new("click")], [new("j")],
            [new("esc")], [new("f")], [new("LMB")], [new("alt")], [sequence with { Actions = [new("w", 100)] }],
            [new GameStep("w", 100) { Actions = [new("m")] }], [new("delay", int.MaxValue)] })
            Assert.Throws<ArgumentException>(() => SupervisorWorker.Slices(sequence with { Actions = bad }));
        Assert.Throws<ArgumentException>(() => SupervisorWorker.Slices(new("f") { Actions = [new("space")] }));
    }

    /// <summary>从诊断直接请求一次短动作。无论执行、场景过期还是执行取消，都在助手下一次推理前恢复。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BurstReturnsControlBeforeNextReview(bool changed, bool cancelled)
    {
        var fake = new Replay { Answer = Stuck with { Hint = "", RequestDiagnosis = true, NextObservationSeconds = 0 } };
        fake.Options.AllowTimedWait = fake.Options.AllowIntervention = true;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [0], 1);
            await WaitUntil(() => fake.Calls == 1 && worker.NeedsFrame);
            fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.CancelGate = true;
            worker.Offer([2], [0], 2);
            await WaitUntil(() => fake.Calls == 2);
            var act = fake.LastInput!.Intervene!;
            await Assert.ThrowsAsync<ArgumentException>(() => act(new("burst") { Actions = [new("w", 100), new("click")] }, fake.LastToken));
            Assert.False(worker.NeedsStep);
            Assert.Equal(0, worker.WaitRemainingSeconds);
            var pending = act(new("burst") { Actions = [new("look", Dx: 50), new("w", 500)] }, fake.LastToken);
            Assert.True(worker.WaitRemainingSeconds > 0);
            await WaitUntil(() => worker.NeedsStep);
            var batch = worker.TakeStep([changed ? 255 : 0], [], 3);
            if (changed) Assert.Null(batch);
            else
            {
                Assert.Null(batch!.Pointer);
                Assert.Equal(23, batch.Actions.Length);
                Assert.Null(worker.TakeStep([0], [], 4));
                worker.Commit(new() { ["observation_index"] = 3, ["advisor_step_id"] = batch.Id,
                    ["action_status"] = cancelled ? "interrupted" : "executed", ["action_completed_at_unix"] = 3.9 });
            }
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([5], [0], 5, 4.1);
            var receipt = await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(5, receipt.View.FrameId);
            Assert.Equal(changed || cancelled ? (int?)null : 4, receipt.Executed);
            Assert.Equal(changed || cancelled, receipt.Rejected is not null);
            Assert.Equal(0, worker.WaitRemainingSeconds);
            Assert.False(worker.NeedsStep);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>复现刷新后错误失去暂停、短动作提前交还、模型超时和旧画面交还。用伪时钟跨越五分钟。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ControlSurvivesRefreshBurstErrorAndSceneChangeUntilReleased(bool send)
    {
        var request = Stuck with { Hint = "", RequestDiagnosis = true, NextObservationSeconds = 0 };
        var fake = new Replay { Answer = request, CancelGate = true };
        fake.Options.AllowTimedWait = fake.Options.AllowIntervention = true;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        var id = 0;
        // 向工作者递交真实请求后的下一帧，避免提前供图。
        async Task<AdvisorHint?> Feed(int shade = 0)
        {
            await WaitUntil(() => worker.NeedsFrame);
            return worker.Offer([(byte)++id], [shade], id, id);
        }
        try
        {
            await Feed();
            await WaitUntil(() => fake.Calls == 1 && worker.NeedsFrame);
            fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await Feed();
            await WaitUntil(() => fake.Calls == 2);
            var first = fake.LastInput!;
            var act = first.Intervene!;
            var begin = act(new("begin") { Intent = new("Look", "Gate open", false) }, fake.LastToken);
            await Feed();
            var start = (await begin).View.FrameId;
            Assert.True(worker.ControlsInput);
            fake.Now = 7;
            foreach (var seconds in new[] { 90, 0, 300 })
            {
                var refresh = first.RefreshWithHold!(seconds, fake.LastToken);
                await Feed();
                Assert.True((await refresh).HoldRemainingSeconds >= 293);
                Assert.True(worker.ControlsInput);
            }
            await Assert.ThrowsAsync<ArgumentException>(() => act(new("click_at", Dx: 0, Dy: 300), fake.LastToken));
            foreach (var step in new GameStep[] { new("burst") { Actions = [new("w", 80)] },
                new("click_at", Dx: 450, Dy: 210) { Intent = new("Open", null, false) } })
            {
                var pending = act(step, fake.LastToken);
                Assert.True(worker.NeedsStep);
                var batch = worker.TakeStep([0], [], id)!;
                if (step.Op == "click_at")
                {
                    Assert.Equal(step, batch.Pointer);
                    Assert.Equal(["LMB"], batch.Actions[0].Keys);
                    Assert.Equal(ActionSlice.Empty, batch.Actions[^1]);
                }
                worker.Commit(new() { ["observation_index"] = id, ["advisor_step_id"] = batch.Id,
                    ["action_status"] = "executed", ["action_completed_at_unix"] = id + .1 });
                await Feed();
                Assert.Equal(id, (await pending).Executed);
                Assert.True(worker.ControlsInput);
            }
            var resultFrame = id;
            fake.Gate.SetException(new HttpRequestException("offline"));
            await WaitUntil(() => worker.NeedsFrame);
            Assert.True(worker.ControlsInput);
            Assert.Equal("error", worker.Status.Phase);
            await Assert.ThrowsAsync<InvalidOperationException>(() => act(new("f"), default));
            fake.Now = 400;
            Assert.Equal(0, worker.WaitRemainingSeconds);
            Assert.True(worker.ControlsInput);
            Assert.True(worker.Status.AdvisorInControl && worker.Status.ControlExpired);
            fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await Feed();
            await WaitUntil(() => fake.Calls == 3);
            var resumed = fake.LastInput!;
            Assert.Equal(AdvisorPhase.Diagnose, resumed.Phase);
            Assert.Equal(start, resumed.Control!.StartFrame);
            Assert.True(resumed.Control.Expired);
            Assert.Equal("Gate open", resumed.Control.ReleaseWhen);
            Assert.Equal(2, resumed.Control.ExecutedBatches);
            Assert.Equal("click_at", resumed.Control.LastInput!.Step.Op);
            Assert.Equal(resultFrame, resumed.Control.After!.Id);
            Assert.Equal(resultFrame - 1, resumed.Control.Before!.Id);
            var late = resumed.Intervene!(new("f"), fake.LastToken);
            Assert.False(worker.NeedsStep);
            await Feed();
            Assert.NotNull((await late).Rejected);
            var restart = resumed.Intervene(new("begin"), fake.LastToken);
            await Feed();
            Assert.Null((await restart).Rejected);
            Assert.Equal(300, worker.WaitRemainingSeconds);
            fake.Answer = request with { RequestDiagnosis = false, Hint = "Unreleased" };
            fake.Gate.SetResult();
            Assert.Null(await Feed());
            await WaitUntil(() => fake.Calls == 4 && worker.NeedsFrame);
            Assert.True(worker.ControlsInput);
            Assert.Equal(start, fake.LastInput!.Control!.StartFrame);
            fake.Answer = request with { RequestDiagnosis = false, Hint = send ? "Go" : "", ReleaseControl = "Open" };
            await Feed();
            await WaitUntil(() => fake.Calls == 5 && worker.NeedsFrame);
            Assert.Null(await Feed(250));
            Assert.True(worker.ControlsInput);
            await Feed(250);
            await WaitUntil(() => fake.Calls == 6 && worker.NeedsFrame);
            var hint = await Feed(250);
            Assert.Equal(send ? "Go" : null, hint?.Text);
            Assert.False(worker.ControlsInput);
            if (hint is not null) worker.Acknowledge(hint);
            Assert.Equal(0, worker.WaitRemainingSeconds);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>同名步骤跨局或任务切换时，不得借用另一次运行的落点。</summary>
    [Fact]
    public void RecallTransitionUsesTheEarlierTaskAndOriginalFrames()
    {
        var entry = new ProgressNote("", "", "", "", "", "", "progress", 0, 20, "first",
            new("Gate", "visible"), FocusUpdate: new("advance", "River", "Gate", "", "", "first", 20));
        var last = entry with { FrameId = 35, TaskUpdate = null, FocusUpdate = null };
        var next = last with { FrameId = 40, TaskUpdate = new("Bridge", "new"),
            InputFrames = new Dictionary<string, int> { ["LMB"] = 37 } };
        var prior = SupervisorWorker.PriorTransition([entry, last, next, entry with { Run = "second" }], "Gate", "River");
        Assert.Equal(new EarlierTransition("first", "Gate", 20, 35, 40, "Bridge", 3, next.InputFrames), prior);
        Assert.Null(SupervisorWorker.PriorTransition([entry, next with { Run = "second" }], "Gate", "River"));
        Assert.Null(SupervisorWorker.PriorTransition([entry, next], "Gate", "Desert"));
        Assert.Null(SupervisorWorker.PriorTransition([entry, next with { TaskUpdate = new("", "lost") }], "Gate", "River"));
    }

    /// <summary>先有受阻观察再授权。一次性消费，场景变化拒绝，未执行时不能提前回传成功。</summary>
    [Theory]
    [InlineData(false, "drag")]
    [InlineData(false, "right_drag")]
    [InlineData(true, "drag")]
    public async Task InterventionRequiresPauseAndActualExecution(bool changed, string drag)
    {
        var fake = new Replay { Answer = Stuck with { Hint = "", RequestDiagnosis = true, NextObservationSeconds = 0,
            Board = [new("tower", "red", 1)] } };
        fake.Options.AllowTimedWait = fake.Options.AllowIntervention = true;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [0], 1);
            await WaitUntil(() => fake.Calls == 1 && worker.NeedsFrame);
            Assert.Null(fake.LastInput!.Intervene);
            fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.CancelGate = true;
            worker.Offer([2], [0], 2);
            await WaitUntil(() => fake.Calls == 2);
            Assert.Equal("red", Assert.Single(fake.LastInput!.Board!).Observed);
            var act = fake.LastInput.Intervene!;
            var early = act(new("f"), fake.LastToken);
            Assert.Equal(300, worker.WaitRemainingSeconds);
            Assert.False(worker.NeedsStep);
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([3], [0], 3);
            Assert.Null((await early).Executed);
            var result = act(new("f"), fake.LastToken);
            Assert.True(worker.NeedsStep);
            var batch = worker.TakeStep([changed ? 255 : 0], [], 3);
            Assert.Null(worker.TakeStep([0], [], 4));
            if (!changed)
            {
                Assert.True(worker.StepActive(batch!.Id));
                worker.Commit(new() { ["observation_index"] = 3, ["action_status"] = "executed" });
                Assert.False(result.IsCompleted);
                worker.Commit(new() { ["observation_index"] = 3, ["advisor_step_id"] = batch.Id,
                    ["action_status"] = "executed", ["action_completed_at_unix"] = 3.9 });
                Assert.False(worker.StepActive(batch.Id));
            }
            else Assert.Null(batch);
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([5], [0], 5, 4.1);
            var receipt = await result.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(5, receipt.View.FrameId);
            Assert.Equal(changed ? (int?)null : 4, receipt.Executed);
            if (!changed)
            {
                async Task<StepReceipt> Act(GameStep command, int observation, bool queued)
                {
                    var pending = act(command, fake.LastToken);
                    Assert.Equal(queued, worker.NeedsStep);
                    if (queued)
                    {
                        var requested = worker.TakeStep([0], [], observation);
                        Assert.Equal(command.Op, requested!.Pointer!.Op);
                        Assert.Equal(450, requested.Pointer.Dx);
                        Assert.Equal(command.Op is "click" or "drag", requested.Actions[0].Keys.Contains("LMB"));
                        Assert.Equal(command.Op == "right_drag", requested.Actions[0].Keys.Contains("RMB"));
                        worker.Commit(new() { ["observation_index"] = observation, ["advisor_step_id"] = requested.Id,
                            ["action_status"] = "executed", ["action_completed_at_unix"] = observation + .1 });
                    }
                    await WaitUntil(() => worker.NeedsFrame);
                    worker.Offer([5], [0], observation + 2, observation + 1.2);
                    return await pending.WaitAsync(TimeSpan.FromSeconds(2));
                }
                Assert.Null((await Act(new("click"), 5, false)).Executed);
                Assert.NotNull((await Act(new("point", Dx: 450, Dy: 210), 7, true)).Executed);
                Assert.NotNull((await Act(new("click"), 9, true)).Executed);
                Assert.Null((await Act(new("click"), 11, false)).Executed);
                Assert.Null((await Act(new(drag, Dx: 800, Dy: 400), 13, false)).Executed);
                Assert.NotNull((await Act(new("point", Dx: 450, Dy: 210), 15, true)).Executed);
                Assert.NotNull((await Act(new(drag, Dx: 800, Dy: 400), 17, true)).Executed);
                // 加载结束的像素变化保留本轮核验，但旧帧上的下一步必须作废。
                worker.Offer(new byte[60], [230], 20);
                Assert.False(fake.LastToken.IsCancellationRequested);
                var stale = act(new("t"), fake.LastToken);
                Assert.Null(worker.TakeStep([0], [], 20));
                await WaitUntil(() => worker.NeedsFrame);
                worker.Offer([5], [230], 22);
                Assert.Null((await stale).Executed);
            }
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, worker.WaitRemainingSeconds);
        }
    }

    /// <summary>先等本次松键实发，再取新图诊断。仅交接时恢复输入，此后核验仍可申请下一次暂停。</summary>
    [Theory]
    [InlineData("advice")]
    [InlineData("recovered")]
    [InlineData("expired")]
    [InlineData("error")]
    [InlineData("stop")]
    public async Task PausedDiagnosisStartsAfterReleaseAndEndsAtHandoff(string mode)
    {
        var request = Stuck with { Hint = "", RequestDiagnosis = true, PauseForDiagnosis = true, NextObservationSeconds = 0 };
        var fake = new Replay { Answer = request, Now = 10, CancelGate = true };
        fake.Options.AllowTimedWait = true;
        fake.Options.AllowIntervention = false;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [1], 1);
            await WaitUntil(() => worker.WaitRemainingSeconds > 0);
            Assert.False(worker.NeedsFrame);
            if (mode == "stop") return;
            // 旧的等待、普通动作和中断帧都不能把诊断提前到松键之前。
            void Commit(int index, string status, string action, double at, bool retained = false) => worker.Commit(new()
            {
                ["observation_index"] = index, ["inference_status"] = status, ["action_status"] = action,
                ["action_retained_keys"] = retained ? new System.Text.Json.Nodes.JsonArray("w") : new System.Text.Json.Nodes.JsonArray(),
                ["inference_finished_monotonic"] = at, ["action_completed_at_unix"] = at + 0.3,
            });
            Commit(1, "advisor_wait", "executed", 9.8);
            Commit(2, "ok", "executed", 10.2);
            Commit(3, "advisor_wait", "interrupted", 10.6);
            Commit(4, "advisor_wait", "executed", 10.8, retained: true);
            Assert.False(worker.NeedsFrame);
            Assert.Equal(1, fake.Calls);
            fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Answer = Stuck with { Hint = mode == "advice" ? Stuck.Hint : "", NextObservationSeconds = 0 };
            Commit(5, "advisor_wait", "executed", 11);
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([7], [10], 7, 11.2);
            await WaitUntil(() => worker.NeedsFrame);
            fake.Now = 12;
            worker.Offer([8], [190], 8);
            await WaitUntil(() => fake.Calls == 2);
            Assert.Equal(AdvisorPhase.Diagnose, fake.LastInput!.Phase);
            Assert.True(fake.LastInput.DiagnosisPaused);
            Assert.Equal(8, fake.LastInput.FrameId);
            Assert.Equal(1, fake.LastInput.ReportedStall?.FrameId);
            Assert.Null(fake.LastInput.Intervene);
            Assert.Equal(298, worker.WaitRemainingSeconds);
            if (mode == "expired")
            {
                fake.Now = 56;
                Assert.Equal(254, worker.WaitRemainingSeconds);
                fake.Now = 309;
                Assert.Equal(1, worker.WaitRemainingSeconds);
                fake.Now = 310;
                Assert.Equal(0, worker.WaitRemainingSeconds);
            }
            if (mode == "error") fake.Gate.SetException(new InvalidOperationException("offline"));
            else fake.Gate.SetResult();
            await WaitUntil(() => worker.NeedsFrame);
            if (mode != "advice")
            {
                Assert.Equal(0, worker.WaitRemainingSeconds);
                return;
            }
            Assert.True(worker.WaitRemainingSeconds > 0);
            var hint = worker.Offer([9], [190], 9);
            Assert.Equal(Stuck.Hint, hint!.Text);
            Assert.Equal(0, worker.WaitRemainingSeconds);
            worker.Acknowledge(hint);
            await WaitUntil(() => worker.NeedsFrame);
            fake.Answer = request with { Outcome = "failed" };
            worker.Offer([10], [190], 10);
            await WaitUntil(() => worker.WaitRemainingSeconds > 0);
            Assert.Equal(AdvisorPhase.Verify, fake.LastInput!.Phase);
            Assert.False(fake.LastInput.DiagnosisPaused);
            Assert.Equal(9, fake.LastInput.LastDelivery!.FrameId);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, worker.WaitRemainingSeconds);
        }
    }

    /// <summary>停步必须由助手显式选择，且需要本局允许等待和交接。</summary>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task LiveDiagnosisDoesNotPause(bool enabled, bool append, bool requested)
    {
        var fake = new Replay { Answer = Stuck with { Hint = "", RequestDiagnosis = true, PauseForDiagnosis = requested } };
        fake.Options.AllowTimedWait = enabled;
        var worker = new SupervisorWorker(fake.Context(append), fake.Options);
        try
        {
            worker.Offer([1], [1], 1);
            await WaitUntil(() => fake.Calls == 1 && worker.NeedsFrame);
            Assert.Equal(0, worker.WaitRemainingSeconds);
            worker.Offer([2], [1], 2);
            await WaitUntil(() => fake.Calls == 2);
            Assert.Equal(AdvisorPhase.Diagnose, fake.LastInput!.Phase);
            Assert.False(fake.LastInput.DiagnosisPaused);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>同一房间反复尝试门把手。</summary>
    private static readonly Assessment Stuck = new("blocked", "Find the exit", "Same locked door",
        "Check the hall", "Try the other door", "Outside", "unknown");

    /// <summary>重开时仅恢复上一次进入该步骤的依据，无标题的试探不覆盖它。清空和结束后不再恢复。</summary>
    [Fact]
    public void UnverifiedHistoryKeepsOnlyTheLastTransition()
    {
        var previous = new ProgressNote("goal", "old", "plan", "", "", "unknown", "progress",
            10, 2, "before", new("Check door", "First chapter"));
        var entry = previous with { Run = "last", At = 30, TaskUpdate = new("Check door", "New chapter") };
        var repeat = entry with { At = 40, TaskUpdate = new("Check door", "Trying again") };
        var other = entry with { TaskUpdate = new("Go north", "Compass") };
        var empty = repeat with { TaskUpdate = new("", "Cleared") };
        var start = repeat with { Run = "now", TaskUpdate = null };
        var candidate = new PriorStep("Check door", "New chapter", 30);
        Assert.Equal(candidate, SupervisorWorker.PreviousStep([previous, entry, repeat, start], "now"));
        Assert.Equal(candidate, SupervisorWorker.PreviousStep([previous, other, entry, repeat], "now"));
        Assert.Equal(candidate, SupervisorWorker.PreviousStep([empty, entry, repeat], "now"));
        Assert.Null(SupervisorWorker.PreviousStep([previous, entry, repeat], "last"));
        Assert.Null(SupervisorWorker.PreviousStep([previous, empty, start], "now"));
        Assert.Null(SupervisorWorker.PreviousStep([entry, start with { State = "complete" }], "now"));
    }

    /// <summary>候选只交给开启站内查询的助手。既不写入任务，也不在助手清除后再次出现。</summary>
    [Theory]
    [InlineData(SearchProvider.Community, true)]
    [InlineData(SearchProvider.Auto, false)]
    public async Task HistoryDoesNotSelectOrRestoreTheTask(SearchProvider provider, bool available)
    {
        var fake = new Replay { Answer = Stuck with { Hint = "", NextObservationSeconds = 0,
            TaskUpdate = new("", "The journal has changed") },
            Saved = [new("goal", "", "", "", "", "unknown", "progress", 2, 10, "old", new("Open gate", "Journal"))] };
        fake.Options.SearchEnabled = true;
        fake.Options.Provider = provider;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [1], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            Assert.Equal(available ? "Open gate" : null, fake.LastInput!.UnverifiedStep?.StepText);
            Assert.Empty(fake.LastInput.TrackedTask);
            Assert.Null(fake.LastInput.LastStepSearch);
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([1], [1], 2);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 2);
            Assert.Null(fake.LastInput!.UnverifiedStep);
            Assert.Empty(fake.LastInput.TrackedTask);
            Assert.Equal(0, worker.Status.Delivered);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>模型可在长检索后重新取图，建议绑定刷新后的签名，不依赖原图的时刻。</summary>
    [Fact]
    public async Task FreshFrameDuringToolCallReplacesSceneReference()
    {
        var fake = new Replay { Refresh = true };
        var worker = new SupervisorWorker(fake.Context(true) with { IntervalMs = 10000 }, fake.Options);
        try
        {
            worker.Offer([1], [0], 1);
            await WaitUntil(() => fake.Calls == 1 && worker.NeedsFrame);
            fake.Now = 30;
            worker.Offer([2], [255], 2);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            var hint = worker.Offer([3], [255], 3);
            Assert.NotNull(hint);
            Assert.False(hint.Replan);
            Assert.Equal("Try the other door", hint.Text);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>模拟长回复期间经过低细节画面。首尾相近时也要核实中途签名，大小变化本身不能拒收。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CheckIntermediateTransitionBeforeReleasingHintOrWait(bool changed, bool wait)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Replay { Gate = gate, Answer = wait ? Stuck with { Hint = "", WaitSeconds = 40 } : Stuck };
        fake.Options.AllowTimedWait = true;
        using var session = new SupervisorSession(fake.Context(true), fake.Options);
        session.OnStatus(new(AgentState.Running));
        try
        {
            Assert.Null(session.Observe(fake, fake, new byte[1820], 5905));
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 1);
            Assert.Null(session.Observe(fake, fake, new byte[1320], 5926));
            Assert.Equal(1, fake.Signatures);
            fake.Brightness = changed ? 255 : 8;
            for (var i = 5930; i <= 5946; i++)
                Assert.Null(session.Observe(fake, fake, new byte[410], i));
            Assert.Equal(2, fake.Signatures);
            Assert.Equal(1, fake.Calls);
            fake.Brightness = 15;
            gate.SetResult();
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            var hint = session.Observe(fake, fake, new byte[1530], 5954);
            Assert.Equal(!changed, hint is not null);
            Assert.Equal(3, fake.Signatures);
            Assert.Equal(0, session.WaitRemainingSeconds);
            if (changed)
            {
                await WaitUntil(() => session.Status.Evidence.Contains("5931"));
                Assert.Empty(session.Status.Hint);
                Assert.Equal(0, session.Status.Delivered);
            }
        }
        finally { gate.TrySetResult(); }
    }

    /// <summary>低细节画面恢复后取消过期观察。上游无论响应取消还是迟到返回，都不能改任务或暂停游戏。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SceneReturnSupersedesOnlyTheActiveReview(bool cooperative)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Replay { Gate = gate, CancelGate = cooperative, Answer = Stuck with
        {
            TaskUpdate = new("Old place", "stale"), SessionMemory = "old memory",
            WaitSeconds = 50, NextObservationSeconds = 90,
        } };
        fake.Options.AllowTimedWait = true;
        var worker = new SupervisorWorker(fake.Context(true) with { IntervalMs = 30000 }, fake.Options);
        try
        {
            worker.Offer(new byte[270], [0], 180);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 1);
            Assert.False(worker.NeedsSignature(539));
            Assert.True(worker.NeedsSignature(540));
            Assert.Null(worker.Offer(new byte[660], [150], 184));
            Assert.True(fake.LastToken.IsCancellationRequested);
            if (!cooperative) gate.SetResult();
            await WaitUntil(() => worker.NeedsFrame);
            Assert.Equal(0, fake.Saves);
            Assert.Equal(0, worker.WaitRemainingSeconds);
            Assert.NotEqual("error", worker.Status.Phase);
            fake.Gate = null;
            fake.Answer = Stuck;
            Assert.Null(worker.Offer(new byte[680], [152], 185));
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            Assert.Equal(2, fake.Calls);
            Assert.Equal(185, fake.LastInput!.FrameId);
            Assert.Null(fake.LastInput.SessionMemory);
            Assert.Empty(fake.LastInput.TrackedTask);
            Assert.Null(fake.LastInput.PreviousObservation);
            Assert.NotNull(worker.Offer(new byte[700], [150], 186));
        }
        finally
        {
            gate.TrySetResult();
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>只拦截签名确认的变化。增长本身只触发一次核对，观察模式不为交接增加采样。</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SizeIncreaseAloneDoesNotCancelAReview(bool append, bool signature)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Replay { Gate = gate, Answer = Stuck with { Hint = "", NextObservationSeconds = 30 } };
        var worker = new SupervisorWorker(fake.Context(append), fake.Options);
        try
        {
            worker.Offer(new byte[200], [80], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 1);
            Assert.Equal(append, worker.NeedsSignature(400));
            if (append) worker.Offer(new byte[400], signature ? [90] : [], 2);
            Assert.False(worker.NeedsSignature(500));
            Assert.False(fake.LastToken.IsCancellationRequested);
            gate.SetResult();
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            Assert.False(worker.NeedsFrame);
        }
        finally
        {
            gate.TrySetResult();
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>一次纯观察答复耗时超过指定间隔时直接取新帧，不额外再等一个周期。</summary>
    [Fact]
    public async Task OrdinaryObservationIntervalIncludesModelTime()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Replay { Gate = gate, Answer = Stuck with { Hint = "", NextObservationSeconds = 8 } };
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [0], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 1);
            fake.Now = 27;
            gate.SetResult();
            await WaitUntil(() => worker.NeedsFrame);
            Assert.Equal(1, fake.Saves);
            Assert.True(fake.Returned.Task.IsCompleted);
            Assert.Equal(0, worker.WaitRemainingSeconds);
        }
        finally
        {
            gate.TrySetResult();
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>助手在中途转场后主动刷新，旧场景的标记不能阻止对新场景的建议。</summary>
    [Fact]
    public async Task FreshFrameResetsIntermediateTransition()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Replay { Gate = gate, Refresh = true };
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer(new byte[200], [90], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 1);
            Assert.True(worker.NeedsSignature(90));
            worker.Offer(new byte[90], [245]);
            Assert.False(worker.NeedsSignature(10));
            gate.SetResult();
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer(new byte[160], [80], 2);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            Assert.NotNull(worker.Offer(new byte[150], [82], 3));
        }
        finally
        {
            gate.TrySetResult();
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>确保只在下一张画面匹配的帧附带一次提示，并区分回执与结果。</summary>
    [Theory]
    [InlineData(0, 1, true, true)]
    [InlineData(255, 1, true, false)]
    [InlineData(0, 20, true, true)]
    [InlineData(0, 1, false, false)]
    public async Task HintIsBoundToFrameAndServer(int signature, int elapsed, bool append, bool accepted)
    {
        var fake = new Replay();
        // 隔离单次建议，避免第二轮独立回复与领取回执并发。
        var worker = new SupervisorWorker(fake.Context(append) with { IntervalMs = 10000 }, fake.Options);
        try
        {
            worker.Offer([1], [0]);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);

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

    /// <summary>大面积面板应作废旧建议和等待。小面积闪动及原有阈值以内的均匀亮度变化不阻止交接。</summary>
    [Theory]
    [InlineData(60, 160, false, false)]
    [InlineData(60, 160, true, false)]
    [InlineData(18, 255, false, true)]
    [InlineData(18, 255, true, true)]
    [InlineData(240, 58, false, true)]
    [InlineData(240, 59, false, false)]
    public async Task CheckPanelChangeAtHandoff(int cells, int difference, bool wait, bool accepted)
    {
        var fake = new Replay { Answer = wait ? Stuck with { Hint = "", WaitSeconds = 12 } : Stuck };
        fake.Options.AllowTimedWait = true;
        var worker = new SupervisorWorker(fake.Context(true) with { IntervalMs = 10000 }, fake.Options);
        try
        {
            worker.Offer([1], new int[240], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            var changed = new int[240];
            Array.Fill(changed, difference, 0, cells);
            var hint = worker.Offer([2], changed, 2);
            Assert.Equal(accepted && !wait, hint is not null);
            Assert.Equal(accepted && wait, worker.WaitRemainingSeconds > 0);
            if (!accepted)
            {
                await WaitUntil(() => worker.NeedsFrame);
                Assert.Equal(0, worker.Status.Delivered);
                Assert.Contains("已改变", worker.Status.Evidence);
            }
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>颜色分布可补足暗场切换的灰度漏判。局部变化、样本缺失或样本规模不同仍按灰度核对。</summary>
    [Theory]
    [InlineData(46, 14, 86, false)]
    [InlineData(46, 20, 80, true)]
    [InlineData(20, 0, 100, true)]
    [InlineData(46, 0, 80, true)]
    [InlineData(46, 0, 0, true)]
    public async Task CompareColorsAtHandoff(int difference, int same, int other, bool accepted)
    {
        var fake = new Replay();
        var worker = new SupervisorWorker(fake.Context(true) with { IntervalMs = 10000 }, fake.Options);
        try
        {
            worker.Offer([1], [0], 1, colors: [100, 0]);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            var hint = worker.Offer([2], [difference], 2, colors: same + other == 0 ? [] : [same, other]);
            Assert.Equal(accepted, hint is not null);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>建议因签名失效被丢弃后，不等待原定的效果观察间隔，不重发也不算作已尝试。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscardedHintRequestsFreshObservationWithoutWaiting(bool changed)
    {
        var fake = new Replay { Answer = Stuck with { NextObservationSeconds = 100, TurnId = "old" } };
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [0], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            Assert.Null(worker.Offer([2], changed ? [255] : [], 2));
            await WaitUntil(() => worker.NeedsFrame);
            Assert.Equal(0, worker.Status.Delivered);
            Assert.Empty(worker.Status.Hint);
            fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 100 };
            Assert.Null(worker.Offer([3], [255], 3));
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 2);
            Assert.Equal(3, fake.LastInput!.FrameId);
            Assert.Equal(0, fake.LastInput.StepDeliveries);
            Assert.Null(fake.LastInput.LastDelivery);
            Assert.Equal("undelivered", fake.LastInput.PreviousObservation!.State);
            Assert.Equal("old", fake.LastInput.PreviousObservation.TurnId);
            Assert.Equal(1, fake.LastInput.PreviousObservation.SourceFrameId);
            Assert.Equal(new HandoffStatus("old", 1, 2, "notSent", fake.LastInput.PreviousObservation.Evidence),
                fake.LastInput.LastHandoff);
            Assert.Contains(changed ? "已改变" : "不可用", fake.LastInput.PreviousObservation.Evidence);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>变更前置说明后保留同一步的物体和历史，实际换任务才清空两者。</summary>
    [Fact]
    public async Task BoardFollowsTheTrackedTaskAcrossPrerequisiteEdits()
    {
        var fake = new Replay();
        var entry = new SceneObject("@1.1", "low", 1);
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            for (var i = 1; i <= 4; ++i)
            {
                fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 0, State = "progress",
                    TaskUpdate = new(i < 3 ? "Gate" : "Forest", "Journal", i == 1 ? "A" : "B"),
                    Board = i == 1 ? [entry] : null, BoardEdits = i == 1 ? [new(1, "update", entry)] : null };
                await WaitUntil(() => worker.NeedsFrame);
                Assert.Null(worker.Offer([(byte)i], [1], i));
                await WaitUntil(() => Volatile.Read(ref fake.Saves) == i);
                Assert.Equal(i is 2 or 3 ? entry : null, fake.LastInput!.Board?.SingleOrDefault());
                Assert.Equal(i is 2 or 3 ? entry : null, fake.LastInput.BoardHistory?.SingleOrDefault()?.Item);
            }
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>同一步检索跨观察可见，换任务后清空，不会自行调用检索或发出建议。</summary>
    [Fact]
    public async Task SearchHistoryFollowsCurrentStep()
    {
        var site = new SiteMatch("Door", "Town", "stepText", 2);
        var lookup = new GuideLookup("public guide", "Gate", 5, 0, false, Match: site, Passages: [new("Door", "Bell", true)]);
        var fake = new Replay();
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            for (var i = 1; i <= 5; ++i)
            {
                fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 0, Lookup = i == 1 ? lookup : null,
                    State = i == 4 ? "complete" : "progress",
                    TaskUpdate = new(i < 3 ? "Gate" : "Forest", "Journal") };
                await WaitUntil(() => worker.NeedsFrame);
                Assert.Null(worker.Offer([(byte)i], [1], i));
                await WaitUntil(() => Volatile.Read(ref fake.Saves) == i);
                Assert.Equal(i is 2 or 3 ? lookup : null, fake.LastInput!.LastStepSearch);
                Assert.Equal(i is 2 or 3 or 4 ? site : null, fake.LastInput.PreviousSiteMatch);
            }
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>同一步可改写和清空记录，切换任务及前置时不携带旧内容。记事本不会单独发出建议。</summary>
    [Fact]
    public async Task StepMemoryOnlyFollowsTheCurrentStep()
    {
        var fake = new Replay();
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            (string Task, string? Requirement, string? Write, string? Previous)[] turns =
            [
                ("Gate", null, "Left blocked", null),
                ("Gate", null, null, "Left blocked"),
                ("Gate", null, " Both blocked ", "Left blocked"),
                ("Gate", null, "", "Both blocked"),
                ("Gate", null, "Need key", null),
                ("Gate", "Find key", null, "Need key"),
                ("Gate", null, "Vault", null),
                ("Gate", "", "Key found", "Vault"),
                ("Camp", null, null, "Key found"),
                ("Camp", null, null, null),
            ];
            var i = 0;
            foreach (var (task, requirement, write, previous) in turns)
            {
                fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 0,
                    TaskUpdate = new(task, "Journal", requirement), StepMemory = write };
                await WaitUntil(() => worker.NeedsFrame);
                Assert.Null(worker.Offer([1], [1], ++i));
                await WaitUntil(() => Volatile.Read(ref fake.Saves) == i);
                Assert.Equal(previous, fake.LastInput!.StepMemory);
                Assert.Equal(0, fake.LastInput.StepDeliveries);
            }
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>未确认的目标跟随本局历史跨接管和任务变化保留。取消、遗漏和新会话均不会错误地结束或继承它。</summary>
    [Fact]
    public async Task PendingGoalSurvivesWorkerReplacementUntilConfirmed()
    {
        var goal = new PendingGoal("Enter", 1, "Sign", "Inside", 1, "Outside");
        var history = new SessionHistory();
        var fake = new Replay();
        var observe = Stuck with { Hint = "", NextObservationSeconds = 0 };
        for (var i = 1; i <= 3; i++)
        {
            fake.Answer = observe with
            {
                TaskUpdate = new(i == 1 ? "Gate" : "Hall", "Journal"),
                GoalUpdate = i switch
                {
                    1 => goal,
                    3 => goal with { Status = "completed", CheckedFrameId = 3, Actual = "Inside" },
                    _ => null,
                },
            };
            var worker = new SupervisorWorker(fake.Context(true), fake.Options, history);
            try
            {
                await WaitUntil(() => worker.NeedsFrame);
                Assert.Null(worker.Offer([1], [2], i));
                await WaitUntil(() => Volatile.Read(ref fake.Saves) == i);
                Assert.Equal(i == 1 ? null : goal, fake.LastInput!.PendingGoal);
                Assert.Equal(i == 3 ? null : goal, history.PendingGoal);
                Assert.Null(new SessionHistory().PendingGoal);
                Assert.Throws<OperationCanceledException>(() => history.Track(null, new CancellationToken(true),
                    goalUpdate: goal with { Status = "obsolete" }));
                Assert.Equal(i == 3 ? null : goal, history.PendingGoal);
            }
            finally
            {
                worker.Stop();
                await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }

    /// <summary>经验只在有效观察结束后提交。新工作者可重新读取，此时步骤和本局笔记均为空。</summary>
    [Fact]
    public async Task ExperiencesAreCommittedOnlyAfterAnAcceptedObservation()
    {
        var fake = new Replay();
        var updated = new ExperienceBook(1, 2, [new(1, "title", "when", "how", "verify", [],
            [new("history", "test", 1, "turn"), new("history", "old", 1, "earlier", 42)])]);
        for (var i = 1; i <= 2; i++)
        {
            fake.Answer = Stuck with { Hint = "", ExperienceChanges = i == 1 ? updated : null,
                SessionMemory = "temporary", NextObservationSeconds = 0, TurnId = "turn" };
            var worker = new SupervisorWorker(fake.Context(false), fake.Options);
            try
            {
                await WaitUntil(() => worker.NeedsFrame);
                Assert.Null(worker.Offer([1], [1], i));
                await WaitUntil(() => Volatile.Read(ref fake.Saves) == i && worker.NeedsFrame);
                Assert.Equal(i - 1, fake.LastInput!.Experiences!.Book.Entries.Length);
                Assert.Null(fake.LastInput.SessionMemory);
                var evidence = Assert.Single(fake.Book.Entries).Evidence;
                Assert.Equal(1, evidence[0].ObservationId);
                Assert.Equal(42, evidence[1].ObservationId);
                Assert.Null(updated.Entries[0].Evidence[0].ObservationId);
            }
            finally
            {
                worker.Stop();
                await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }

    /// <summary>仅助手写入的本局记录跨越换步和前置，省略保留、空串清除。新工作者不继承。</summary>
    [Fact]
    public async Task SessionNotesFollowOnlyTheirWorker()
    {
        var fake = new Replay();
        (string Task, string? Prerequisite, string? Write, string? Expected)[] turns =
        [
            ("Road", null, " Bridge on left ", null),
            ("Hall", null, null, "Bridge on left"),
            ("Hall", "Unlock", "Bell upstairs", "Bridge on left"),
            ("", "", null, "Bell upstairs"),
            ("Road", null, " ", "Bell upstairs"),
            ("Road", null, "Back road", null),
        ];
        var i = 0;
        foreach (var run in new[] { turns, turns[..1] })
        {
            var worker = new SupervisorWorker(fake.Context(true), fake.Options);
            try
            {
                foreach (var (task, prerequisite, write, expected) in run)
                {
                    fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 0,
                        TaskUpdate = new(task, "Journal", prerequisite), SessionMemory = write };
                    await WaitUntil(() => worker.NeedsFrame);
                    Assert.Null(worker.Offer([1], [1], ++i));
                    await WaitUntil(() => Volatile.Read(ref fake.Saves) == i);
                    Assert.Equal(expected, fake.LastInput!.SessionMemory);
                    Assert.Null(fake.LastInput.StepMemory);
                }
            }
            finally
            {
                worker.Stop();
                await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }

    /// <summary>只保留首次追踪时的进度作比较，同名步骤内改写现场记忆不会覆盖起点。前置或任务变化后不再携带。</summary>
    [Theory]
    [InlineData("progress", "Found two clues")]
    [InlineData("blocked", null)]
    public async Task OriginProgressFollowsTheReportedStep(string state, string? initial)
    {
        var fake = new Replay();
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            (string Task, string? Prerequisite, string? Expected)[] turns =
            [
                ("Clues", null, null),
                ("Clues", null, initial),
                ("Clues", "Solve lock", initial),
                ("Next room", "", null),
                ("", "", "Opened gate"),
                ("", "", null),
            ];
            var i = 0;
            foreach (var (task, prerequisite, expected) in turns)
            {
                fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 0, State = i == 0 ? state : "progress",
                    TaskUpdate = new(task, "Journal", prerequisite), StepMemory = "New position",
                    GoalChange = i == 0 ? " Found two clues " : i == 3 ? "Opened gate" : "Moved" };
                await WaitUntil(() => worker.NeedsFrame);
                Assert.Null(worker.Offer([1], [1], ++i));
                await WaitUntil(() => Volatile.Read(ref fake.Saves) == i);
                Assert.Equal(expected, fake.LastInput!.TaskStart?.GoalChangeAtStart);
            }
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>只有助手请求才做独立诊断。未确认结果时持续复查，失败后可用新图再诊断。</summary>
    [Fact]
    public async Task SeparateBlockedObservationDiagnosisAndAcknowledgedVerification()
    {
        var observe = Stuck with { Hint = "", NextObservationSeconds = 0, RequestDiagnosis = true };
        var goal = new PendingGoal("Enter", 1, "Sign", "Inside", 1, "Outside");
        var fake = new Replay { Answer = observe with { GoalUpdate = goal } };
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [2], 1);
            await WaitUntil(() => fake.Calls == 1 && worker.NeedsFrame);
            Assert.Equal(AdvisorPhase.Watch, fake.LastInput!.Phase);
            fake.Answer = Stuck with { NextObservationSeconds = 0, TurnId = "A" };
            Assert.Null(worker.Offer([2], [2], 2));
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 2);
            Assert.Equal(AdvisorPhase.Diagnose, fake.LastInput!.Phase);
            Assert.Equal(2, fake.LastInput.FrameId);
            Assert.Equal(1, fake.LastInput.ReportedStall?.FrameId);
            Assert.Equal(observe.Evidence, fake.LastInput.ReportedStall?.Evidence);
            Assert.Equal(goal, fake.LastInput.PendingGoal);
            var hint = worker.Offer([3], [2], 3);
            Assert.NotNull(hint);
            worker.Acknowledge(hint);
            await WaitUntil(() => worker.NeedsFrame);
            fake.Answer = observe with { Outcome = "unknown" };
            Assert.Null(worker.Offer([4], [2], 4));
            await WaitUntil(() => fake.Calls == 3 && worker.NeedsFrame);
            Assert.Equal(AdvisorPhase.Verify, fake.LastInput!.Phase);
            Assert.Equal(3, fake.LastInput.LastDelivery!.FrameId);
            Assert.Equal(new HandoffStatus("A", 2, 3, "delivered", null), fake.LastInput.LastHandoff);
            Assert.Equal(goal, fake.LastInput.PendingGoal);
            Assert.Equal(1, fake.LastInput.ReportedStall?.FrameId);
            fake.Answer = observe with { Outcome = "failed" };
            Assert.Null(worker.Offer([5], [2], 5));
            await WaitUntil(() => fake.Calls == 4 && worker.NeedsFrame);
            Assert.Equal(AdvisorPhase.Verify, fake.LastInput!.Phase);
            Assert.Equal(1, fake.LastInput.ReportedStall?.FrameId);
            fake.Answer = observe with { RequestDiagnosis = false };
            Assert.Null(worker.Offer([6], [2], 6));
            await WaitUntil(() => fake.Calls == 5 && worker.NeedsFrame);
            Assert.Equal(AdvisorPhase.Diagnose, fake.LastInput!.Phase);
            Assert.Equal("A", fake.LastInput.LastFailedAttempt?.TurnId);
            Assert.Equal(5, fake.LastInput.ReportedStall?.FrameId);
            Assert.Null(worker.Offer([7], [2], 7));
            await WaitUntil(() => fake.Calls == 6 && worker.NeedsFrame);
            Assert.Equal(AdvisorPhase.Watch, fake.LastInput!.Phase);
            Assert.Null(fake.LastInput.ReportedStall);
            Assert.Equal(1, worker.Status.Delivered);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>原步骤完成、切换追踪、结束前置均与任务线的完成分开记录，终止后不能恢复更早的任务线。</summary>
    [Theory]
    [InlineData("complete")]
    [InlineData("abandon_wrong_identity")]
    public void FocusSurvivesOrdinaryStepsUntilExplicitlyClosed(string action)
    {
        var focus = new TaskFocus("start", "Lighthouse", "Find boat", "Beacon lit", "Log", "old", 5);
        var notes = new List<ProgressNote>();
        SupervisorWorker.Remember(notes, Stuck with { FocusUpdate = focus }, "watching", 1, 5, "old");
        SupervisorWorker.Remember(notes, Stuck with { TaskUpdate = new("Other boat", "Selected") },
            "complete", 2, 10, "old");
        Assert.Equal(focus, SupervisorWorker.ActiveTask(notes));
        var next = focus with { Action = "advance", Checkpoint = "Climb", Run = "new", FrameId = 15 };
        SupervisorWorker.Remember(notes, Stuck with { FocusUpdate = next }, "progress", 3, 15, "new");
        Assert.Equal(next, SupervisorWorker.ActiveTask(notes));
        SupervisorWorker.Remember(notes, Stuck with { FocusUpdate = next with { Action = action } },
            "watching", 4, 16, "new");
        Assert.Null(SupervisorWorker.ActiveTask(notes));
        var view = new SessionHistory().Snapshot(notes, 18);
        Assert.Equal([4, 3, 2, 1], view.Read(new("task_changes", 10)).Observations!.Select(o => o.Id));
        Assert.Equal([4, 3, 1], view.Read(new("observations", 10, Find: "Lighthouse")).Observations!.Select(o => o.Id));
    }

    /// <summary>核验阶段发现追踪已变且恢复建议失败，仍使用上局的原任务和本次回执复诊。</summary>
    [Fact]
    public async Task WrongTrackerDoesNotSuppressRequestedDiagnosis()
    {
        var focus = new TaskFocus("start", "Lighthouse", "Find boat", "Beacon lit", "Log", "prior", 11);
        var fake = new Replay
        {
            Saved = [new("", "", "", "", "", "", "progress", Run: "prior", FocusUpdate: focus)],
            Answer = Stuck with { TurnId = "restore", NextObservationSeconds = 0 },
        };
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [2], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            Assert.Equal(focus, fake.LastInput!.ActiveTask);
            var sent = worker.Offer([2], [2], 2);
            Assert.NotNull(sent);
            fake.Answer = Stuck with { Hint = "", Outcome = "failed", RequestDiagnosis = true,
                TaskUpdate = new("Deliver meal", "New tracker"), Evidence = "Wrong destination" };
            worker.Acknowledge(sent);
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([3], [2], 3);
            await WaitUntil(() => fake.Calls == 2 && worker.NeedsFrame);
            Assert.Equal(AdvisorPhase.Verify, fake.LastInput!.Phase);
            fake.Answer = Stuck with { Hint = "" };
            worker.Offer([4], [2], 4);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) >= 5);
            var input = fake.LastInput!;
            Assert.Equal(AdvisorPhase.Diagnose, input.Phase);
            Assert.Equal("Wrong destination", input.ReportedStall?.Evidence);
            Assert.Equal(focus, input.ActiveTask);
            Assert.Equal("Deliver meal", input.TrackedTask);
            Assert.Equal("restore", input.LastFailedAttempt?.TurnId);
            Assert.Equal("delivered", input.LastHandoff?.Status);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>连续更新不挤掉前一步原图索引，任务结束后不延续过时的切换。</summary>
    [Fact]
    public void TaskMarkerSkipsRepeatTracking()
    {
        ProgressNote[] notes =
        [
            new("", "", "", "", "", "", "progress", FrameId: 8, Run: "run", TaskUpdate: new("Dock", "map")),
            new("", "", "", "", "", "", "watching", FrameId: 24, Run: "run", TaskUpdate: new("Boat", "visible")),
            new("", "", "", "", "", "", "watching", FrameId: 30, Run: "run", TaskUpdate: new("Boat", "same")),
        ];
        Assert.Equal(new TaskMarker("Dock", "run", 8), SupervisorWorker.PreviousTask(notes, "Boat"));
        Assert.Null(SupervisorWorker.PreviousTask([.. notes, notes[2] with { State = "complete" }], "Boat"));
    }

    /// <summary>以请求帧登记尝试，零间隔复查也须等回执。后续助手能区分最近失败和原任务出处。</summary>
    [Fact]
    public async Task AttemptStartsAtDeliveryAndNextObservationSeesTheFailure()
    {
        var fake = new Replay { Answer = Stuck with { NextObservationSeconds = 0,
            TaskUpdate = new("Exit the hall", "Journal"), TurnId = "first" } };
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [4], 1137);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            fake.Now = 2;
            var hint = worker.Offer([2], [4], 1145)!;
            Assert.NotNull(hint);
            Assert.False(worker.NeedsFrame);
            fake.Answer = Stuck with { Hint = "", Outcome = "failed" };
            worker.Acknowledge(hint);
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([3], [5], 1172);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) >= 4);
            var input = fake.LastInput!;
            Assert.Equal(1145, input.LastDelivery!.FrameId);
            Assert.Equal(1137, input.LastDelivery.SourceFrameId);
            Assert.Equal(0, input.LastDelivery.SourceAt);
            Assert.Equal(1, input.StepDeliveries);
            Assert.Equal(2, input.LastDelivery.At);
            Assert.Equal(1137, input.TrackedTaskFrameId);
            Assert.Null(input.LastFailedAttempt);
            fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 0,
                TaskUpdate = new("Exit the hall", "Journal", "Find the key") };
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([4], [5], 1180);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 3);
            Assert.Equal("first", fake.LastInput!.LastFailedAttempt!.TurnId);
            Assert.Equal("Same locked door", fake.LastInput.LastFailedAttempt.Evidence);
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([5], [5], 1190);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 4);
            Assert.Equal("Find the key", fake.LastInput!.Prerequisite);
            Assert.Null(fake.LastInput.LastFailedAttempt);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>服务报错后释放助手，不错误地登记一次尝试或暂停游戏。</summary>
    [Fact]
    public async Task FailedRequestReleasesObserverAndNeverHoldsInput()
    {
        var fake = new Replay { Answer = Stuck with { NextObservationSeconds = 0, ReviewHoldSeconds = 30 } };
        fake.Options.AllowTimedWait = true;
        using var session = new SupervisorSession(fake.Context(true), fake.Options);
        using var stop = new StopSignal();
        var server = new FakeModelServer().Reply(new InvalidOperationException("offline"));
        var encoder = new FakeEncoder();
        var step = new InferenceStep(server, encoder, fake, FrameSize.Parse("1280x720"), stop, session);
        session.OnStatus(new(AgentState.Running));
        session.Observe(fake, encoder, [1], 0);
        await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
        await step.RunAsync(fake, "goal", "system", 1);
        await WaitUntil(() => Volatile.Read(ref fake.Saves) == 2);
        Assert.Equal(0, session.Status.Delivered);
        Assert.Equal(0, session.WaitRemainingSeconds);
        fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 10 };
        await WaitUntil(() =>
        {
            session.Observe(fake, encoder, [2], 2);
            return Volatile.Read(ref fake.Calls) == 2;
        });
        Assert.Null(fake.LastInput!.LastDelivery);
        Assert.Equal("undelivered", fake.LastInput.PreviousObservation!.State);
        Assert.Equal("unconfirmed", fake.LastInput.LastHandoff?.Status);
    }

    /// <summary>取图时明确申请临时等待。复查的场景可与初始场景不同，回复、出错或超时即恢复。</summary>
    [Theory]
    [InlineData("observe")]
    [InlineData("deliver")]
    [InlineData("stale")]
    [InlineData("error")]
    [InlineData("expired")]
    [InlineData("release")]
    public async Task InspectionUsesFreshSceneAndReleasesInputs(string mode)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Replay { Gate = gate, Answer = mode is "deliver" or "stale" ? Stuck : Stuck with { Hint = "" } };
        fake.Options.AllowTimedWait = true;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [5], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 1);
            var inspect = fake.LastInput!.RefreshWithHold!;
            Assert.Equal(0, worker.WaitRemainingSeconds);
            var refresh = inspect(14, default);
            Assert.Equal(14, worker.WaitRemainingSeconds);
            fake.Now = 2;
            worker.Offer([2], [235], 2);
            var view = await refresh.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(2, view.FrameId);
            Assert.Equal(12, view.HoldRemainingSeconds);
            Assert.Equal(12, view.WaitRemainingSeconds);
            Assert.Equal(2, view.ReviewElapsedSeconds);
            fake.Now = mode == "expired" ? 20 : 6;
            Assert.Equal(mode == "expired" ? 0 : 8, worker.WaitRemainingSeconds);
            if (mode == "release")
            {
                refresh = inspect(0, default);
                worker.Offer([3], [235], 3);
                await refresh.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(0, worker.WaitRemainingSeconds);
            }
            if (mode == "error") gate.SetException(new InvalidOperationException("offline"));
            else gate.SetResult();
            await WaitUntil(() => worker.NeedsFrame);
            if (mode is "deliver" or "stale")
            {
                var hint = worker.Offer([4], [mode == "stale" ? 5 : 232], 4);
                Assert.Equal(mode == "deliver", hint is not null);
                if (hint is not null) worker.Acknowledge(hint);
            }
            Assert.Equal(0, worker.WaitRemainingSeconds);
        }
        finally
        {
            gate.TrySetResult();
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>未开放定时等待或只能观察时，模型无法获得临时等待接口。</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task InspectionRequiresExplicitAccess(bool enabled, bool append)
    {
        var fake = new Replay { Answer = Stuck with { Hint = "" } };
        fake.Options.AllowTimedWait = enabled;
        var worker = new SupervisorWorker(fake.Context(append), fake.Options);
        try
        {
            worker.Offer([1], [10], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 1);
            Assert.NotNull(fake.LastInput!.Refresh);
            Assert.Null(fake.LastInput.RefreshWithHold);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>完整回复计时排除交接延迟。复查提前结束或报错即恢复，不取消普通等待和后续复查。</summary>
    [Theory]
    [InlineData("observed")]
    [InlineData("failed")]
    [InlineData("rescheduled")]
    [InlineData("ordinary")]
    [InlineData("expired")]
    public async Task ReviewReportsActualDurationAndReleasesOnlyItsOwnHold(string mode)
    {
        var hold = Stuck with { NextObservationSeconds = 0, ReviewHoldSeconds = 30 };
        var fake = new Replay { Answer = mode == "ordinary" ? hold with { Hint = "", WaitSeconds = 30 } : hold,
            Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        fake.Options.AllowTimedWait = true;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [0], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 1);
            Assert.Null(fake.LastInput!.PreviousReviewSeconds);
            fake.Now = 7.2;
            fake.Gate.SetResult();
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Answer = mode == "rescheduled" ? hold : Stuck with { Hint = "" };
            fake.Now = 10;
            var hint = worker.Offer([2], [0], 2);
            if (mode == "ordinary") Assert.Null(hint);
            else worker.Acknowledge(hint!);
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([3], [0], 3);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 2);
            Assert.Equal(7.2, fake.LastInput!.PreviousReviewSeconds);
            Assert.Equal(30, fake.LastInput.WaitRemainingSeconds);
            fake.Now = mode == "expired" ? 41 : 17;
            Assert.Equal(mode == "expired" ? 0 : 23, worker.WaitRemainingSeconds);
            var refresh = fake.LastInput.Refresh!(default);
            worker.Offer([3], [0], 4);
            var view = await refresh.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Null(view.HoldRemainingSeconds);
            Assert.Equal(mode == "expired" ? 31 : 7, view.ReviewElapsedSeconds);
            Assert.Equal(mode == "expired" ? 0 : 23, view.WaitRemainingSeconds);
            Assert.Equal(view.WaitRemainingSeconds, worker.WaitRemainingSeconds);
            if (mode == "failed") fake.Gate.SetException(new InvalidOperationException("offline"));
            else fake.Gate.SetResult();
            if (mode == "rescheduled")
            {
                await WaitUntil(() => worker.NeedsFrame);
                worker.Acknowledge(worker.Offer([4], [0], 5)!);
            }
            await WaitUntil(() => worker.NeedsFrame);
            Assert.Equal(mode switch { "ordinary" => 23, "rescheduled" => 30, _ => 0 }, worker.WaitRemainingSeconds);
        }
        finally
        {
            fake.Gate!.TrySetResult();
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>长观察间隔可由实际按键提前唤醒一次。未执行的动作、旧批次和其他键无效。</summary>
    [Theory]
    [InlineData(true, 8)]
    [InlineData(false, 8)]
    [InlineData(false, 0)]
    public async Task ScheduledInputReviewUsesOnlyTheFirstExecutedMatch(bool send, double seconds)
    {
        var fake = new Replay { Answer = Stuck with { Hint = send ? "Check" : "",
            NextObservationSeconds = 90, ReviewOnInput = new("K", seconds) } };
        fake.Options.AllowTimedWait = true;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        void CommitBatch(int index, string key, string status)
        {
            worker.History.Started(index, [new(0, 0, 0, [key])]);
            worker.Commit(new() { ["observation_index"] = index, ["action_status"] = status });
        }
        try
        {
            worker.History.Capture(0, 1, [7]);
            worker.Offer([1], [0], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            var hint = worker.Offer([2], [0], 2);
            if (send) worker.Acknowledge(Assert.IsType<AdvisorHint>(hint));
            else Assert.Null(hint);
            fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 0 };
            CommitBatch(0, "k", "executed");
            CommitBatch(1, "k", "discarded");
            CommitBatch(2, "s", "executed");
            Assert.False(worker.NeedsFrame);
            Assert.Equal(0, worker.WaitRemainingSeconds);
            fake.Now = 10;
            CommitBatch(3, "k", "executed");
            CommitBatch(4, "k", "executed");
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([4], [2], 6);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 2);
            Assert.Equal(new InputReviewResult("k", 4), fake.LastInput!.InputReview);
            Assert.Equal(seconds, fake.LastInput.WaitRemainingSeconds);
            Assert.Equal(send ? 1 : 0, worker.Status.Delivered);
            Assert.Equal(send, fake.LastInput.LastDelivery is not null);
            fake.Gate.SetResult();
            await WaitUntil(() => worker.NeedsFrame);
            Assert.Equal(0, worker.WaitRemainingSeconds);
            worker.Offer([5], [2], 7);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 3);
            Assert.Null(fake.LastInput!.InputReview);
        }
        finally
        {
            fake.Gate?.TrySetResult();
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>复查时跳过动作完成前采集的在途帧。原暂停照常倒计时，系统时钟回拨也只重取一次。</summary>
    [Theory]
    [InlineData(42.453, 42.671, 3, true)]
    [InlineData(42.480, 42.671, 0, true)]
    [InlineData(42.481, 42.671, 3, false)]
    [InlineData(41, 41.2, 3, true)]
    public async Task InputReviewSkipsAnOverlappingCaptureOnce(double first, double next, double hold, bool retry)
    {
        var fake = new Replay { Answer = Stuck with { Hint = "Check", NextObservationSeconds = 90,
            ReviewOnInput = new("m", hold) } };
        fake.Options.AllowTimedWait = true;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.History.Capture(4150, 1, [1]);
            worker.Offer([1], [0], 4151);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            var hint = Assert.IsType<AdvisorHint>(worker.Offer([2], [0], 4178));
            worker.Acknowledge(hint);
            fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Now = 10;
            worker.History.Started(4177, [new(0, 0, 0, ["m"])]);
            worker.Commit(new() { ["observation_index"] = 4177, ["action_status"] = "executed",
                ["action_completed_at_unix"] = 42.480 });
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([3], [0], 4180, first);
            if (retry)
            {
                await WaitUntil(() => worker.NeedsFrame || Volatile.Read(ref fake.Calls) > 1);
                Assert.Equal(1, Volatile.Read(ref fake.Calls));
                fake.Now += 0.2;
                worker.Offer([4], [0], 4181, next);
            }
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 2);
            Assert.Equal(retry ? 4181 : 4180, fake.LastInput!.FrameId);
            Assert.Equal(new InputReviewResult("m", 4178), fake.LastInput.InputReview);
            Assert.Equal(Math.Max(0, hold - (retry ? 0.2 : 0)), fake.LastInput.WaitRemainingSeconds, 3);
        }
        finally
        {
            worker.Stop();
            fake.Gate?.TrySetResult();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>复现取图后、答复前的动作。只有纯观察会提前回看，不能补停或让旧动作替代新指令。</summary>
    [Theory]
    [InlineData("observe", 1271)]
    [InlineData("send", 0)]
    [InlineData("older", 0)]
    [InlineData("discarded", 0)]
    [InlineData("other", 0)]
    public async Task ReviewCatchesInputDuringAnalysisWithoutRetroactiveHold(string mode, int caught)
    {
        var fake = new Replay { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously),
            Answer = Stuck with { Hint = mode == "send" ? "Try" : "", NextObservationSeconds = 90,
                ReviewOnInput = new("space", 2) } };
        fake.Options.AllowTimedWait = true;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        void Batch(int id, string key, string status)
        {
            worker.History.Started(id - 1, [new(0, 0, 0, [key])]);
            worker.Commit(new() { ["observation_index"] = id - 1, ["action_status"] = status });
        }
        try
        {
            worker.History.Capture(1257, 1, [1]);
            Batch(1258, "space", "executed");
            worker.Offer([1], [0], 1259);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 1);
            if (mode != "older")
                foreach (var id in new[] { 1268, 1271 })
                    Batch(id, mode == "other" ? "w" : "space", mode == "discarded" ? "discarded" : "executed");
            fake.Gate.SetResult();
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            var hint = worker.Offer([2], [0], 1276);
            if (mode == "send") worker.Acknowledge(Assert.IsType<AdvisorHint>(hint));
            else Assert.Null(hint);
            fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 90 };
            if (caught == 0) Batch(1278, "space", "executed");
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([3], [0], 1280);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 2);
            var expected = caught > 0 ? new InputReviewResult("space", null, caught) : new InputReviewResult("space", 1278);
            Assert.Equal(expected, fake.LastInput!.InputReview);
            Assert.Equal(caught > 0 ? 0 : 2, fake.LastInput.WaitRemainingSeconds);
            Assert.Equal(mode == "send" ? 1 : 0, worker.Status.Delivered);
        }
        finally
        {
            fake.Gate?.TrySetResult();
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>超时、画面变化、交接失败和关闭等待均不引起暂停。立即停止会取消尚未到期的预约。</summary>
    [Theory]
    [InlineData("timeout")]
    [InlineData("changed")]
    [InlineData("failed")]
    [InlineData("stop")]
    [InlineData("disabled")]
    [InlineData("readonly")]
    public async Task InputReviewNeverHoldsOnMissOrCancellation(string mode)
    {
        var fake = new Replay { Answer = Stuck with { Hint = mode == "failed" ? "Go" : "",
            NextObservationSeconds = mode == "stop" ? 10000000 : 0.04, ReviewOnInput = new("s", 30) } };
        fake.Options.AllowTimedWait = mode != "disabled";
        var worker = new SupervisorWorker(fake.Context(mode != "readonly"), fake.Options);
        try
        {
            worker.Offer([1], [0], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 10 };
            if (mode is not ("disabled" or "readonly"))
            {
                var hint = worker.Offer([2], [mode == "changed" ? 255 : 1], 2);
                if (mode == "failed") worker.Acknowledge(Assert.IsType<AdvisorHint>(hint), false);
                else Assert.Null(hint);
            }
            if (mode == "stop") return;
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([3], [0], 3);
            await WaitUntil(() => Volatile.Read(ref fake.Calls) == 2);
            if (mode == "timeout") Assert.Equal(new InputReviewResult("s", null), fake.LastInput!.InputReview);
            else Assert.Null(fake.LastInput!.InputReview);
            Assert.Equal(0, worker.WaitRemainingSeconds);
            Assert.Equal(0, worker.Status.Delivered);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>仅在已授权的成功交接后启动短暂复查。按回执时刻计时，过期后继续运行。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReviewIsTimedFromAcceptance(bool enabled)
    {
        var fake = new Replay { Answer = Stuck with { NextObservationSeconds = 3, ReviewHoldSeconds = 7 } };
        fake.Options.AllowTimedWait = enabled;
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [0], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            var hint = worker.Offer([2], [0], 2)!;
            fake.Now = 4;
            Assert.Equal(0, worker.WaitRemainingSeconds);
            worker.Acknowledge(hint);
            fake.Now = 6;
            Assert.Equal(0, worker.WaitRemainingSeconds);
            fake.Now = 7;
            Assert.Equal(enabled ? 7 : 0, worker.WaitRemainingSeconds);
            fake.Now = 14;
            Assert.Equal(0, worker.WaitRemainingSeconds);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>等待中仍采集并释放模型按键。到期、接管与撤权都能恢复请求，不会把计时当作纠偏回执。</summary>
    [Theory]
    [InlineData("expired")]
    [InlineData("takeover")]
    [InlineData("disable")]
    public async Task TimedWaitKeepsObservingAndResumes(string end)
    {
        var fake = new Replay { Answer = Stuck with { Hint = "", WaitSeconds = 65, NextObservationSeconds = 4 } };
        fake.Options.AllowTimedWait = true;
        using var session = new SupervisorSession(fake.Context(true), fake.Options);
        using var stop = new StopSignal();
        var server = new FakeModelServer();
        var encoder = new FakeEncoder();
        var step = new InferenceStep(server, encoder, fake, FrameSize.Parse("1280x720"), stop, session);
        session.OnStatus(new(AgentState.Running));
        session.Observe(fake, encoder, [1], 0);
        await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
        var idle = await step.RunAsync(fake, "goal", "system", 1);
        Assert.Equal("advisor_wait", idle.Record["inference_status"]!.GetValue<string>());
        Assert.Equal(65, session.Status.WaitRemainingSeconds);
        Assert.NotEmpty(idle.Action);
        Assert.All(idle.Action, action => Assert.Equal(ActionSlice.Empty, action));
        fake.Now = 64;
        await step.RunAsync(fake, "goal", "system", 2);
        Assert.Equal(2, encoder.Encoded);
        Assert.Empty(server.Requests);
        Assert.Equal(0, session.Status.Delivered);
        if (end == "expired") fake.Now = 65;
        if (end == "disable")
        {
            fake.Options.AllowTimedWait = false;
            session.Configure(fake.Options);
        }
        if (end == "takeover")
        {
            session.OnStatus(new(AgentState.UserTakeover));
            session.OnStatus(new(AgentState.Running));
        }
        Assert.Equal(0, session.WaitRemainingSeconds);
        await step.RunAsync(fake, "goal", "system", 3);
        Assert.Single(server.Requests);
    }

    /// <summary>助手在等待中仍可复核并用新建议或零秒恢复，权限关闭或场景变化不会激活等待。</summary>
    [Theory]
    [InlineData("resume")]
    [InlineData("hint")]
    [InlineData("scene")]
    [InlineData("permission")]
    public async Task WaitIsBoundToSceneAndCanBeEndedEarly(string mode)
    {
        var fake = new Replay { Answer = Stuck with { Hint = "", WaitSeconds = 40, NextObservationSeconds = 0 } };
        fake.Options.AllowTimedWait = mode != "permission";
        var worker = new SupervisorWorker(fake.Context(true), fake.Options);
        try
        {
            worker.Offer([1], [0], 1);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
            Assert.Null(worker.Offer([2], [mode == "scene" ? 255 : 0], 2));
            if (mode is "scene" or "permission")
            {
                Assert.Equal(0, worker.WaitRemainingSeconds);
                return;
            }
            fake.Now = 8;
            fake.Answer = mode == "hint" ? Stuck : Stuck with { Hint = "", WaitSeconds = 0 };
            await WaitUntil(() => worker.NeedsFrame);
            worker.Offer([3], [0], 3);
            await WaitUntil(() => Volatile.Read(ref fake.Saves) == 2);
            Assert.Equal(32, fake.LastInput!.WaitRemainingSeconds);
            var hint = worker.Offer([4], [0], 4);
            Assert.Equal(mode == "hint", hint is not null);
            Assert.Equal(0, worker.WaitRemainingSeconds);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>真实调度器走完等待与恢复，观察编号连续，等待帧不会消耗用户设置的推理次数。</summary>
    [Fact]
    public async Task IdleBatchesKeepFrameNumbersAndPreserveRequestBudget()
    {
        using var env = new TestEnvironment();
        var fake = new Replay { Answer = Stuck with { Hint = "", WaitSeconds = 0.3, NextObservationSeconds = 3 } };
        fake.Options.AllowTimedWait = true;
        using var session = new SupervisorSession(fake.Context(true) with { Clock = env.Clock }, fake.Options);
        var log = new MemoryRunLog();
        var model = new FakeModelServer();
        var inference = new InferenceStep(model, env.Encoder, env.Clock, FrameSize.Parse("1280x720"), env.Stop, session);
        var options = new AgentLoopOptions
        {
            Instruction = "goal", SystemPrompt = "system", MaxSteps = 2, HandoffReleaseKeys = new HashSet<string> { "w" },
        };
        var loop = new AgentLoop(options, env.Game, model, inference, log, new FakeTakeover(), env.Clock, env.Monitor,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        env.Frames.Brightness = _ => 0;
        session.OnStatus(new(AgentState.Running));
        session.Observe(fake, env.Encoder, [1]);
        await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
        fake.Answer = Stuck with { Hint = "", NextObservationSeconds = 3 };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var registration = timeout.Token.Register(env.Stop.Set);
        loop.Run();
        Assert.Equal(2, model.Requests.Count);
        var entries = log.Records.ToArray();
        Assert.True(entries.Length > 2);
        Assert.Equal(Enumerable.Range(1, entries.Length), entries.Select(item => item.Step));
        Assert.Equal("advisor_wait", entries[0].Record.GetString("inference_status"));
        Assert.Equal("completed", entries[^1].Record.GetString("inference_status"));
        Assert.Empty(env.Game.ActiveKeys);
    }

    /// <summary>未启用不读记忆、不计算签名。阻塞中的模型不会阻止新帧，接管或关闭后迟到结果无效。</summary>
    [Theory]
    [InlineData(AgentState.UserTakeover)]
    [InlineData(AgentState.FocusLost)]
    [InlineData(AgentState.ContextReset)]
    [InlineData(AgentState.Stopped)]
    public async Task CancelDropsLateRepliesAndSkipsDisabledCapture(AgentState reason)
    {
        var fake = new Replay { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously),
            Answer = Stuck with { ExperienceChanges = new(1, 1, []) } };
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
        Assert.Equal(0, fake.Book.Revision);
    }

    /// <summary>跨接管保留同局追踪任务，临时目标和普通成功不会改写初始目标或任务。</summary>
    [Fact]
    public async Task TaskSurvivesDetoursAndPausesUntilExplicitChange()
    {
        var fake = new Replay();
        using var session = new SupervisorSession(fake.Context(false), fake.Options);
        session.OnStatus(new(AgentState.Running));
        var change = new TaskUpdate("Reach the harbor", "Selected in journal");
        fake.Answer = Stuck with { TaskUpdate = change };
        session.Observe(fake, fake, [1]);
        await WaitUntil(() => Volatile.Read(ref fake.Saves) == 1);
        Assert.Equal(change.Task, session.Status.TrackedTask);
        session.OnStatus(new(AgentState.UserTakeover));
        session.OnStatus(new(AgentState.Running));
        fake.Answer = Stuck with { Objective = "Find shelter", Outcome = "success" };
        session.Observe(fake, fake, [2]);
        await WaitUntil(() => Volatile.Read(ref fake.Saves) == 2);
        Assert.Equal("goal", fake.LastInput!.Goal);
        Assert.Equal(change.Task, fake.LastInput.TrackedTask);
        Assert.Equal(change.Task, session.Status.TrackedTask);
        Assert.Equal("Find shelter", session.Status.Objective);
        Assert.Equal("goal", session.Status.Goal);
    }

    /// <summary>不继承另一局的目标，忽略缺少依据的变更，支持确认完成后清除。</summary>
    [Fact]
    public void TaskChangesBelongOnlyToOneRun()
    {
        var history = new SessionHistory();
        Assert.Equal("A", history.Track(new("A", "journal", "P"), default));
        Assert.Equal("A", history.Track(new("B", ""), default));
        Assert.Equal("P", history.Prerequisite);
        Assert.Equal("A", history.Track(new("A", "unlocked", ""), default));
        Assert.Empty(history.Prerequisite);
        Assert.Empty(new SessionHistory().Track(null, default));
        Assert.Throws<OperationCanceledException>(() => history.Track(new("B", "late"), new(true)));
        Assert.Equal("A", history.Track(null, default));
        Assert.Equal("B", history.Track(new("B", "user switched"), default));
        Assert.Empty(history.Track(new("", "completed"), default));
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
        Assert.Equal(102, history.Count);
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
        /// <summary>模拟能够及时响应取消的服务。默认保留迟到答复。</summary>
        internal bool CancelGate;
        /// <summary>迟到响应返回的通知。</summary>
        internal TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>外部调用令牌。</summary>
        internal CancellationToken LastToken;
        /// <summary>观察、签名和持久化调用统计。</summary>
        internal int Calls, Signatures, Loads, Saves;
        /// <summary>下一次采样时模拟的画面亮度。</summary>
        internal int Brightness;
        /// <summary>模拟模型主动申请当前画面。</summary>
        internal bool Refresh;
        /// <summary>回放指定的本轮观察结果。</summary>
        internal Assessment Answer = Stuck;
        /// <summary>核对每次观察的初始目标和独立任务。</summary>
        internal AdvisorInput? LastInput;
        /// <summary>创建与生产环境相同、采样间隔缩短的上下文。</summary>
        internal SupervisorContext Context(bool append) => new(this, this, this, this, "sample", "goal", append, append, default, 1);
        /// <inheritdoc />
        public async Task<Assessment> AssessAsync(SupervisorSettings settings, AdvisorInput input, CancellationToken token)
        {
            LastToken = token;
            LastInput = input;
            Interlocked.Increment(ref Calls);
            if (Gate is not null) await (CancelGate ? Gate.Task.WaitAsync(token) : Gate.Task);
            Returned.TrySetResult();
            if (Refresh)
            {
                var next = await input.Refresh!(token);
                Assert.Equal(2, next.FrameId);
                return Stuck with { Replan = false };
            }
            return Answer;
        }
        /// <inheritdoc />
        public Task<bool> ProbeAsync(SupervisorSettings options, CancellationToken token) => throw new NotSupportedException();
        /// <inheritdoc />
        public Task<GuideSource[]> FindAsync(SupervisorSettings options, GuideRequest query, CancellationToken token) => throw new NotSupportedException();
        /// <inheritdoc />
        public ProgressNote[] Load(string scope) { Interlocked.Increment(ref Loads); return Saved; }
        /// <summary>跨工作者的经验快照，供回放检查取消和提交行为。</summary>
        internal ExperienceBook Book = new(0, 1, []);
        /// <inheritdoc />
        public ExperienceContext LoadExperiences(string game, string scope) => new("history", Book);
        /// <inheritdoc />
        public void SaveExperiences(string game, ExperienceBook changes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Book = changes;
        }
        /// <summary>同目标在此前运行保存的观察。</summary>
        internal ProgressNote[] Saved { get; init; } = [];
        /// <inheritdoc />
        public void Append(string scope, int id, ProgressNote note, CancellationToken token) => Interlocked.Increment(ref Saves);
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
        public int[] ComputeSignature(IFrameLease frame) { Signatures++; return [Brightness]; }
    }
}
