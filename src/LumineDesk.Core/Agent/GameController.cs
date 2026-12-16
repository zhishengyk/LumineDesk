using LumineDesk.Core.Ports;
using LumineDesk.Core.Telemetry;
using Microsoft.Extensions.Logging;
using LumineDesk.Core.Application;

namespace LumineDesk.Core.Agent;

/// <summary>
/// 控制一个已在运行的游戏窗口（原版 <c>GeneralGameEnv</c> 的逻辑部分）：取帧、焦点管理和动作执行。
/// 截图、按键和窗口操作通过 Port 交给 Platform 实现。
/// <para>
/// 线程约定（与原版一致）：动作批次执行期间，动作线程是输入状态的唯一拥有者；
/// 协调线程只在没有批次执行时取帧、复位或松键。
/// </para>
/// </summary>
public sealed partial class GameController : IDisposable
{
    /// <summary>时间参数。</summary>
    private readonly GameControllerOptions _options;

    /// <summary>游戏窗口。</summary>
    private readonly IGameWindow _window;

    /// <summary>键鼠输入。</summary>
    private readonly IInputSink _input;

    /// <summary>截图器。</summary>
    private readonly IFrameSource _frames;

    /// <summary>图像处理，用于计算画面签名。</summary>
    private readonly IFrameEncoder _encoder;

    /// <summary>高精度等待，只在动作线程上使用。</summary>
    private readonly IPreciseWaiter _waiter;

    /// <summary>时钟。</summary>
    private readonly IClock _clock;

    /// <summary>状态通知。</summary>
    private readonly IAgentMonitor _monitor;

    /// <summary>日志。</summary>
    private readonly ILogger _logger;

    /// <summary>创建控制器。</summary>
    public GameController(GameControllerOptions options, IGameWindow window, IInputSink input, IFrameSource frames,
        IFrameEncoder encoder, IPreciseWaiter waiter, IClock clock, StopSignal stop, IAgentMonitor monitor, ILogger logger)
    {
        _options = options;
        _window = window;
        _input = input;
        _frames = frames;
        _encoder = encoder;
        _waiter = waiter;
        _clock = clock;
        Stop = stop;
        _monitor = monitor;
        _logger = logger;
    }

    /// <summary>共享的停止信号。</summary>
    public StopSignal Stop { get; }

    /// <summary>单个动作切片时长（秒）。</summary>
    public double ActionDuration => _options.ActionDurationSeconds;

    /// <summary>已检查停止时抛出异常（原版 <c>_check_stop</c>）。</summary>
    public void CheckStop() => Stop.ThrowIfSet();

    /// <summary>
    /// 等待指定秒数（原版 <c>_wait</c>）。在动作线程执行批次时使用高精度计时器，否则使用普通等待。
    /// </summary>
    /// <exception cref="OperationCanceledException">等待期间触发停止。</exception>
    public void Wait(double seconds)
    {
        bool stopped;
        if (_executingRealtime && seconds > 0 && !Stop.IsSet
            && Environment.CurrentManagedThreadId == _realtimeThreadId)
        {
            stopped = _waiter.Wait(seconds, Stop.Token);
        }
        else
        {
            stopped = Stop.Wait(Math.Max(0, seconds));
        }

        if (stopped)
        {
            Stop.ThrowIfSet();
        }
    }

    /// <summary>开启或解除鼠标范围限制。</summary>
    public void SetCursorClip(bool enabled) => _window.SetCursorClip(enabled);

    /// <summary>快速单击在同一输入线程先移动再复核。任何一次检查失败都不发按键。</summary>
    internal bool PreparePointer(int x, int y, string? op) => op switch
    {
        "point" => TryPoint(x, y, false),
        "click_at" => TryPoint(x, y, false) && TryPoint(x, y, true),
        "click" or "drag" or "right_drag" => TryPoint(x, y, true),
        _ => false,
    };

    /// <summary>仍在原游戏且无人接管时，才可定位或确认游戏内的可见指针。</summary>
    internal bool TryPoint(int x, int y, bool verifyOnly)
    {
        CheckStop();
        AssertGameFocus();
        return _window.TryPoint(x, y, verifyOnly);
    }

    /// <summary>松开所有输入，解除鼠标范围限制（原版 <c>close</c>）。</summary>
    public void Dispose()
    {
        try
        {
            ExecuteNoOp();
        }
        finally
        {
            _window.SetCursorClip(false);
        }
    }

    /// <summary>窗口不可用时抛出异常（原版检查 <c>IsWindow</c> 的位置）。</summary>
    private void EnsureWindow()
    {
        if (_window.Validate() is { } error)
        {
            throw new SessionFailureException(SessionFailureKind.WindowLost, error);
        }
    }
}
