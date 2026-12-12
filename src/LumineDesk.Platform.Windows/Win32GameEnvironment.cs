using LumineDesk.Core.Ports;
using LumineDesk.Platform.Windows.Capture;
using LumineDesk.Platform.Windows.Guard;
using LumineDesk.Platform.Windows.Imaging;
using LumineDesk.Platform.Windows.Input;
using LumineDesk.Platform.Windows.Timing;
using LumineDesk.Platform.Windows.Window;

namespace LumineDesk.Platform.Windows;

/// <summary>
/// 一次会话使用的 Windows 环境（原版 <c>GeneralGameEnv</c> 的环境部分）。释放时停止截图、卸载钩子并解除鼠标范围限制。
/// </summary>
public sealed class Win32GameEnvironment : IGameEnvironment
{
    /// <summary>截图器。</summary>
    private readonly CaptureSource _frames;

    /// <summary>人手接管检测。</summary>
    private readonly UserMouseGuard _takeover;

    /// <summary>高精度等待。</summary>
    private readonly HighResolutionWaiter _waiter;

    /// <summary>编码器。</summary>
    private readonly FrameEncoder _encoder;

    /// <summary>游戏窗口。</summary>
    private readonly Win32GameWindow _window;

    /// <summary>组装环境，取得各组件的所有权。</summary>
    internal Win32GameEnvironment(Win32GameWindow window, CaptureSource frames, FrameEncoder encoder,
        HighResolutionWaiter waiter, UserMouseGuard takeover)
    {
        _window = window;
        Input = new ScanCodeInput(window);
        _frames = frames;
        _encoder = encoder;
        _waiter = waiter;
        _takeover = takeover;
    }

    /// <inheritdoc />
    public IGameWindow Window => _window;

    /// <inheritdoc />
    public IInputSink Input { get; }

    /// <inheritdoc />
    public IFrameSource Frames => _frames;

    /// <inheritdoc />
    public IFrameEncoder Encoder => _encoder;

    /// <inheritdoc />
    public IPreciseWaiter Waiter => _waiter;

    /// <inheritdoc />
    public IUserTakeoverSignal Takeover => _takeover;

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            _window.SetCursorClip(false);
        }
        finally
        {
            _takeover.Dispose();
            _frames.Dispose();
            _waiter.Dispose();
            _encoder.Dispose();
        }
    }
}
