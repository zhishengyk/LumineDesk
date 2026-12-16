using LumineDesk.Core.Ports;

namespace LumineDesk.Core.Tests.Fakes;

/// <summary>可编程的游戏窗口。</summary>
public sealed class FakeWindow : IGameWindow
{
    /// <summary>其他程序的窗口句柄。</summary>
    public const nint OtherWindow = 99;

    /// <summary>当前前台窗口。</summary>
    public volatile int Foreground = 1;

    /// <summary>窗口是否已关闭。</summary>
    public volatile bool Closed;

    /// <summary>是否最小化。</summary>
    public volatile bool Minimized;

    /// <summary>调用 RequestForeground 时是否切到前台。</summary>
    public volatile bool AcceptForegroundRequest = true;

    /// <summary>RequestForeground 的调用次数。</summary>
    public int ForegroundRequests;

    /// <summary>最近一次设置的鼠标范围限制。</summary>
    public volatile bool CursorClip;

    /// <inheritdoc />
    public nint Handle => 1;

    /// <inheritdoc />
    public string Title => "Fake Game";

    /// <inheritdoc />
    public string? Validate() => Closed ? "The selected game window has closed" : null;

    /// <inheritdoc />
    public bool IsMinimized() => Minimized;

    /// <inheritdoc />
    public nint GetForegroundWindow() => Foreground;

    /// <inheritdoc />
    public void Restore() => Minimized = false;

    /// <inheritdoc />
    public void RequestForeground()
    {
        Interlocked.Increment(ref ForegroundRequests);
        if (AcceptForegroundRequest)
        {
            Foreground = (int)Handle;
        }
    }

    /// <inheritdoc />
    public void SetCursorClip(bool enabled) => CursorClip = enabled;

    /// <summary>测试控制的客户区指针位置，默认不可核实。</summary>
    public (int X, int Y)? Pointer { get; set; }

    /// <summary>模拟移动或复核时窗口、光标发生变化，默认拒绝。</summary>
    public Func<int, int, bool, bool>? OnPoint { get; set; }

    /// <inheritdoc />
    public bool TryPoint(int x, int y, bool verifyOnly) => OnPoint?.Invoke(x, y, verifyOnly) == true;

    /// <inheritdoc />
    public (int X, int Y)? CursorPosition() => Pointer;

    /// <summary>切走焦点。</summary>
    public void LoseFocus() => Foreground = (int)OtherWindow;

    /// <summary>切回游戏。</summary>
    public void GainFocus() => Foreground = (int)Handle;
}
