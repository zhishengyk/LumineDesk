using LumineDesk.Core.Agent;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;
using LumineDesk.Core.Telemetry;
using LumineDesk.Core.Tests.Fakes;
using LumineDesk.Core.Application;

namespace LumineDesk.Core.Tests.Agent;

/// <summary>游戏控制器：输入执行、焦点处理与取帧。</summary>
public class GameControllerTests
{
    /// <summary>单次调用先移动再复核，失败就不进入输入路径，原 click 不能补定位。</summary>
    [Theory]
    [InlineData("click_at", true, true, true, "mv")]
    [InlineData("click_at", false, true, false, "m")]
    [InlineData("click_at", true, false, false, "mv")]
    [InlineData("click", true, false, false, "v")]
    [InlineData("unknown", true, true, false, "")]
    public void DirectClickChecksPointerBeforePress(string op, bool move, bool verify, bool expected, string calls)
    {
        using var env = new TestEnvironment(new() { ActionDurationSeconds = 0 });
        var trace = "";
        env.Window.OnPoint = (x, y, check) =>
        {
            Assert.Equal((420, 310), (x, y));
            trace += check ? "v" : "m";
            return check ? verify : move;
        };
        Assert.Equal(expected, env.Game.PreparePointer(420, 310, op));
        Assert.Equal(calls, trace);
        Assert.Empty(env.Input.Events);
    }

    /// <summary>覆盖背包、商店、购回、修理行、游戏中央、边缘及无从核对的指针。</summary>
    [Theory]
    [InlineData(982, 648, false)]
    [InlineData(673, 930, false)]
    [InlineData(108, 357, false)]
    [InlineData(125, 470, false)]
    [InlineData(35, 470, true)]
    [InlineData(500, 500, true)]
    [InlineData(649, 450, true)]
    [InlineData(650, 450, false)]
    [InlineData(-1, -1, false)]
    public void ClickGuard_FiltersOnlyNewMousePresses(int x, int y, bool permit)
    {
        using var env = new TestEnvironment(new() { ActionDurationSeconds = 0,
            BlockedClickRegions = [new(650, 450, 1000, 1000), new(0, 145, 194, 445), new(109, 445, 194, 501)] });
        env.Window.Pointer = x < 0 ? null : (x, y);
        env.Game.Step([new ActionSlice(0, 0, 0, ["RMB", "LMB", "w"])]);
        Assert.Equal(permit, env.Input.Events.Contains("down:RMB"));
        Assert.Equal(permit, env.Input.Events.Contains("down:LMB"));
        Assert.Contains("down:w", env.Input.Events);
        Assert.Empty(env.Game.ActiveKeys);
    }

    /// <summary>跨批次移出后不补按，原手势结束才重新许可；已按下时移入仍能正常松开。</summary>
    [Fact]
    public void ClickGuard_LatchesDeniedButtonUntilRelease()
    {
        using var env = new TestEnvironment(new() { ActionDurationSeconds = 0, BlockedClickRegions = [new(650, 450, 1000, 1000)] });
        var down = new ActionSlice(0, 0, 0, ["RMB"]);
        env.Window.Pointer = (750, 600);
        env.Game.Step([down], () => true);
        env.Window.Pointer = (400, 400);
        env.Game.Step([down, ActionSlice.Empty]);
        Assert.Empty(env.Input.Events);
        env.Game.Step([down], () => true);
        env.Window.Pointer = (990, 620);
        env.Game.Step([ActionSlice.Empty]);
        Assert.Equal(["down:RMB", "up:RMB"], env.Input.Events);
    }

    /// <summary>保护仅随当前游戏配置生效，坐标错误不能静默放行。</summary>
    [Fact]
    public void ClickGuard_ValidatesAndIsolatesProfiles()
    {
        var settings = new AppSettings();
        var profile = settings.Games["world_of_warcraft_cn"];
        profile.BlockedClickRegions = [new(0, 0, 1000, 1000)];
        var resolved = GameConfigResolver.Resolve(settings, "world_of_warcraft_cn");
        profile.BlockedClickRegions.Clear();
        Assert.Single(resolved.BlockedClickRegions);
        Assert.Empty(GameConfigResolver.Resolve(settings, "genshin_impact_cn").BlockedClickRegions);
        profile.BlockedClickRegions.Add(new(10, 20, 10, 1000));
        Assert.Throws<ArgumentException>(() => GameConfigResolver.Resolve(settings, "world_of_warcraft_cn"));
    }

    /// <summary>源帧龄包含发布前延迟，但原版陈旧帧判断与发布时刻元数据不变。</summary>
    [Fact]
    public void Observe_ReportsSourceAgeWithoutChangingPublishAge()
    {
        var clock = new ManualClock();
        using var env = new TestEnvironment(clock: clock);
        env.Frames.CaptureTiming = new FrameCaptureTiming(clock.Now - 0.02, clock.Now - 3, 0.1, 4, 0.3, 20);
        var (frame, metadata) = env.Game.Observe();
        using (frame)
        {
            Assert.Equal(clock.UnixNow, metadata.CapturedAtUnix);
            Assert.Equal(0, metadata.AgeMs);
            Assert.Equal(3000.0, metadata.SourceAgeMs);
            Assert.Equal(env.Frames.CaptureTiming, metadata.CaptureTiming);
            Assert.Equal(3000.0, metadata.ToJson().GetDouble("observation_source_age_ms"));
        }
    }

    /// <summary>切片依次按键、移动、滚轮；按住的键跨切片不重复按下；批次结束后全部松开。</summary>
    [Fact]
    public void Step_ExecutesSlicesAndReleasesAtEnd()
    {
        using var env = new TestEnvironment();
        env.Game.Step([new ActionSlice(3, -4, 0, ["w"]), new ActionSlice(0, 0, 1, ["w", "space"]), new ActionSlice(0, 0, 0, ["space"])]);
        Assert.Equal(
            ["down:w", "move:3,-4", "down:space", "wheel:1", "up:w", "up:space"],
            env.Input.Events);
        Assert.Empty(env.Game.ActiveKeys);
    }

    /// <summary>动作中途撤回授权立即松开按键，后续切片和交接都不得执行。</summary>
    [Fact]
    public void Step_RevokedInputReleasesWithoutCompletingOrHandingOff()
    {
        using var env = new TestEnvironment();
        var executed = 0;
        env.Game.Step([new(0, 0, 0, ["w"]), new(0, 0, 0, ["space"])],
            keepInputs: () => throw new InvalidOperationException(), onSlice: _ => executed++,
            onBatchComplete: () => throw new InvalidOperationException(), continueInput: () => executed == 0);
        Assert.Equal(1, executed);
        Assert.Equal(["down:w", "up:w"], env.Input.Events);
        Assert.Empty(env.Game.ActiveKeys);
    }

    /// <summary>keepInputs 返回 true 时保留按住的键。</summary>
    [Fact]
    public void Step_KeepsInputsWhenRequested()
    {
        using var env = new TestEnvironment();
        env.Game.Step([new ActionSlice(0, 0, 0, ["w"])], keepInputs: () => true);
        Assert.Equal(new HashSet<string> { "w" }, env.Game.ActiveKeys);
        env.Game.ExecuteNoOp();
        Assert.Empty(env.Game.ActiveKeys);
    }

    /// <summary>按住 Ctrl 时屏蔽 F12，把停止组合键留给操作者。</summary>
    [Fact]
    public void Step_FiltersF12WhileCtrlHeld()
    {
        using var env = new TestEnvironment();
        env.Game.Step([new ActionSlice(0, 0, 0, ["ctrl", "f12"]), new ActionSlice(0, 0, 0, ["f12"])]);
        Assert.Equal(["down:ctrl", "up:ctrl", "down:f12", "up:f12"], env.Input.Events);
    }

    /// <summary>超出范围的鼠标值被拒绝。</summary>
    [Fact]
    public void Step_RejectsOutOfRangeMouse()
    {
        using var env = new TestEnvironment();
        Assert.Throws<ArgumentException>(() => env.Game.Step([new ActionSlice(10001, 0, 0, [])]));
        Assert.Throws<ArgumentException>(() => env.Game.Step([new ActionSlice(0, 0, -121, [])]));
    }

    /// <summary>松键失败重试 3 次后报错，且该键仍记为按住。</summary>
    [Fact]
    public void ReleaseKeys_RetriesThenFails()
    {
        using var env = new TestEnvironment();
        env.Game.Step([new ActionSlice(0, 0, 0, ["w"])], keepInputs: () => true);
        env.Input.FailRelease.Add("w");
        var error = Assert.Throws<InvalidOperationException>(() => env.Game.ReleaseKeys(["w"]));
        Assert.Contains("w", error.Message);
        Assert.Contains("w", env.Game.ActiveKeys);
        env.Input.FailRelease.Clear();
        env.Game.ExecuteNoOp();
    }

    /// <summary>批次中失焦：松开输入、暂停并解除鼠标限制；切回后重新按下已按住的键并继续。</summary>
    [Fact]
    public void Step_PausesOnFocusLossAndResumes()
    {
        using var env = new TestEnvironment();
        env.Window.CursorClip = true;
        var lost = false;
        env.Input.OnEvent = text =>
        {
            if (text == "down:w" && !lost)
            {
                lost = true;
                env.Window.LoseFocus();
                Task.Delay(100).ContinueWith(_ => env.Window.GainFocus());
            }
        };

        env.Game.Step([new ActionSlice(0, 0, 0, ["w"]), new ActionSlice(0, 0, 0, ["w"])]);
        Assert.Equal(["down:w", "up:w", "down:w", "up:w"], env.Input.Events);
        Assert.True(env.Window.CursorClip);
        var states = env.Monitor.Statuses.Select(status => status.State).ToList();
        Assert.Equal([AgentState.FocusLost, AgentState.Running], states);

        // 失焦的切片含等待时间，不计入切片耗时偏差；只有第二个切片被上报。
        var slice = Assert.Single(env.Monitor.Slices);
        Assert.Equal(env.Options.ActionDurationSeconds, slice.Target, 9);
    }

    /// <summary>失焦超过等待时长则报错，并且不留下按住的键。</summary>
    [Fact]
    public void Step_FailsWhenFocusDoesNotReturn()
    {
        using var env = new TestEnvironment();
        env.Input.OnEvent = text =>
        {
            if (text == "down:w")
            {
                env.Window.LoseFocus();
            }
        };

        var error = Assert.Throws<SessionFailureException>(() =>
            env.Game.Step([new ActionSlice(0, 0, 0, ["w"]), new ActionSlice(0, 0, 0, ["w"])]));
        Assert.Contains("focus was lost", error.Message);
        Assert.Equal(SessionFailureKind.FocusTimeout, error.Kind);
        Assert.Empty(env.Game.ActiveKeys);
        Assert.False(env.Window.CursorClip);
    }

    /// <summary>取帧前自动聚焦：请求前台成功后恢复鼠标限制并返回新帧。</summary>
    [Fact]
    public void Observe_RefocusesAutomatically()
    {
        using var env = new TestEnvironment();
        env.Window.LoseFocus();
        env.Window.Minimized = true;
        var (frame, metadata) = env.Game.Observe();
        using (frame)
        {
            Assert.Equal(1, env.Window.ForegroundRequests);
            Assert.False(env.Window.Minimized);
            Assert.True(env.Window.CursorClip);
            Assert.Equal(frame.FrameId, metadata.FrameId);
        }
    }

    /// <summary>自动聚焦失败且操作者没有切回时报错（原版：先等 2 秒，再等 10 秒）。</summary>
    [Fact]
    public void Observe_FailsWhenRefocusTimesOut()
    {
        using var env = new TestEnvironment();
        env.Window.LoseFocus();
        env.Window.AcceptForegroundRequest = false;
        var error = Assert.Throws<SessionFailureException>(() => env.Game.Observe());
        Assert.Contains("Unable to focus", error.Message);
        Assert.Equal(SessionFailureKind.FocusTimeout, error.Kind);
        Assert.Contains(env.Monitor.Statuses, status => status.State == AgentState.FocusLost);
    }

    /// <summary>窗口关闭时报错。</summary>
    [Fact]
    public void Observe_FailsWhenWindowClosed()
    {
        using var env = new TestEnvironment();
        env.Window.Closed = true;
        Assert.Equal(SessionFailureKind.WindowLost, Assert.Throws<SessionFailureException>(() => env.Game.Observe()).Kind);
    }

    /// <summary>画面陈旧且超时没有新帧时报错。</summary>
    [Fact]
    public void ReadObservation_FailsOnStaleFrames()
    {
        using var env = new TestEnvironment(new GameControllerOptions
        {
            ActionDurationSeconds = 0.005, RefocusSeconds = 0.1, FocusWaitSeconds = 0.3,
            FirstFrameTimeoutSeconds = 0.3, MaxFrameAgeSeconds = 0.05,
        });
        using (env.Frames.TryAcquireLatest())
        {
        }

        env.Frames.Frozen = true;
        Thread.Sleep(100);
        var error = Assert.Throws<SessionFailureException>(() => env.Game.ReadObservation());
        Assert.Contains("No fresh screenshot", error.Message);
        Assert.Equal(SessionFailureKind.Capture, error.Kind);
        Assert.All(env.Frames.Issued, frame => Assert.True(frame.Disposed));
    }

    /// <summary>截图出错或没有帧时报错。</summary>
    [Fact]
    public void ReadObservation_ReportsCaptureFailures()
    {
        using var env = new TestEnvironment();
        env.Frames.Error = new IOException("device lost");
        Assert.Contains("device lost", Assert.Throws<SessionFailureException>(() => env.Game.ReadObservation()).Message);

        env.Frames.Error = null;
        env.Frames.Empty = true;
        Assert.Equal(SessionFailureKind.Capture, Assert.Throws<SessionFailureException>(() => env.Game.ReadObservation()).Kind);
    }

    /// <summary>复位时关闭 CapsLock、松开 Shift/Alt，并丢弃复位前截到的帧。</summary>
    [Fact]
    public void Reset_ClearsCapsLockAndModifiers()
    {
        using var env = new TestEnvironment();
        env.Input.CapsLock = true;
        using (env.Frames.TryAcquireLatest())
        {
        }

        env.Game.Reset();
        Assert.False(env.Input.CapsLock);
        Assert.Equal(["down:capslock", "up:capslock", "up:shift", "up:alt"], env.Input.Events);
        var (frame, _) = env.Game.ReadObservation();
        using (frame)
        {
            Assert.True(frame.FrameId > 1);
        }
    }

    /// <summary>停止后任何操作都抛出取消异常。</summary>
    [Fact]
    public void Stop_CancelsOperations()
    {
        using var env = new TestEnvironment();
        env.Stop.Set();
        Assert.Throws<OperationCanceledException>(() => env.Game.Observe());
        Assert.Throws<OperationCanceledException>(() => env.Game.Step([new ActionSlice(0, 0, 0, ["w"])]));
    }

    /// <summary>画面签名按帧缓存，同一帧只计算一次。</summary>
    [Fact]
    public void ContinuityObservation_CachesSignaturePerFrame()
    {
        using var env = new TestEnvironment();
        env.Frames.Frozen = true;
        var first = env.Game.ContinuityObservation(true);
        var second = env.Game.ContinuityObservation(true);
        Assert.NotNull(first);
        Assert.Equal(first!.FrameId, second!.FrameId);
        Assert.Same(first.Signature, second.Signature);
        Assert.Empty(env.Game.ContinuityObservation(false)!.Signature);
    }
}
