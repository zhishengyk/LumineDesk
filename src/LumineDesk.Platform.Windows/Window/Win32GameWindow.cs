using LumineDesk.Core.Ports;
using LumineDesk.Platform.Windows.Native;

namespace LumineDesk.Platform.Windows.Window;

/// <summary>
/// 选中的游戏窗口。所有坐标为物理像素。
/// </summary>
public sealed class Win32GameWindow : IGameWindow
{
    /// <summary>保护鼠标范围限制的状态。</summary>
    private readonly object _clipLock = new();

    /// <summary>是否应当限制指针范围。</summary>
    private bool _clipEnabled;

    /// <summary>创建环境前首次校验成功后固定客户区尺寸。</summary>
    private (int Width, int Height)? _initialSize;

    /// <summary>仅原生 720p 客户区需要换算可见指针位移。</summary>
    internal bool Is720p => _initialSize is (1280, 720);

    /// <summary>创建窗口对象。</summary>
    public Win32GameWindow(nint handle)
    {
        Handle = handle;
        Title = WindowGeometry.GetTitle(handle);
    }

    /// <inheritdoc />
    public nint Handle { get; }

    /// <inheritdoc />
    public string Title { get; }

    /// <inheritdoc />
    public (int X, int Y)? CursorPosition() => WindowGeometry.InPhysicalPixels<(int, int)?>(() =>
    {
        if (!WindowGeometry.TryGetClientScreenRect(Handle, out var rect) ||
            _initialSize != (rect.Width, rect.Height) || !User32.GetCursorPos(out var cursor) ||
            cursor.X < rect.Left || cursor.X >= rect.Right || cursor.Y < rect.Top || cursor.Y >= rect.Bottom ||
            User32.WindowFromPoint(cursor) != Handle || User32.GetForegroundWindow() != Handle)
            return null;
        return ((cursor.X - rect.Left) * 1000 / rect.Width, (cursor.Y - rect.Top) * 1000 / rect.Height);
    });

    /// <summary>只在当前游戏的客户区定位，下一帧必须另行核对同一位置后才能单击。</summary>
    public unsafe bool TryPoint(int x, int y, bool verifyOnly)
    {
        if (x is < 1 or > 999 || y is < 1 or > 999 || User32.GetForegroundWindow() != Handle ||
            !WindowGeometry.TryGetClientScreenRect(Handle, out var rect) || _initialSize != (rect.Width, rect.Height))
            return false;
        var point = new Point { X = rect.Left + x * rect.Width / 1000, Y = rect.Top + y * rect.Height / 1000 };
        var info = new CursorInfo { Size = (uint)sizeof(CursorInfo) };
        if (!User32.GetCursorInfo(ref info) || (info.Flags & User32.CursorShowing) == 0 || info.Cursor == 0 ||
            User32.WindowFromPoint(point) != Handle || User32.GetForegroundWindow() != Handle) return false;
        if (!verifyOnly) return Input.ScanCodeInput.MoveToPoint(point.X, point.Y);
        return User32.GetCursorPos(out var cursor) && cursor.X == point.X && cursor.Y == point.Y;
    }

    /// <summary>
    /// 检查窗口：已关闭、尺寸不受支持或运行中发生尺寸变化时返回错误。
    /// 窗口仍在前台且开启了范围限制时，顺带确认限制没有被游戏或系统覆盖（窗口移动后也会随之更新）。
    /// </summary>
    public string? Validate()
    {
        return WindowGeometry.InPhysicalPixels(() =>
        {
            if (!User32.IsWindow(Handle))
            {
                return "The selected game window has closed";
            }

            if (WindowGeometry.CheckClientSize(Handle, out var size, _initialSize) is { } error)
            {
                return error;
            }

            _initialSize ??= size;
            RefreshCursorClip();
            return null;
        });
    }

    /// <inheritdoc />
    public bool IsMinimized() => User32.IsIconic(Handle);

    /// <inheritdoc />
    public nint GetForegroundWindow() => User32.GetForegroundWindow();

    /// <inheritdoc />
    public void Restore() => User32.ShowWindow(Handle, User32.SwRestore);

    /// <summary>
    /// 请求切到前台，不等待结果（与原版相同：Windows 可能拒绝，由调用方等待焦点）。
    /// </summary>
    public void RequestForeground() => User32.SetForegroundWindow(Handle);

    /// <summary>
    /// 开启时把指针限制在客户区内（只在游戏处于前台时生效，切回前台后由 <see cref="Validate"/> 补上）；
    /// 解除时调用 ClipCursor(NULL)，保证用户切到其他程序后鼠标不被锁住。
    /// </summary>
    public void SetCursorClip(bool enabled)
    {
        lock (_clipLock)
        {
            _clipEnabled = enabled;
            if (enabled)
            {
                WindowGeometry.InPhysicalPixels(() =>
                {
                    ApplyClip();
                    return 0;
                });
            }
            else
            {
                Release();
            }
        }
    }

    /// <summary>无条件解除指针范围限制（会话结束、进程退出时调用）。</summary>
    public static unsafe void Release() => User32.ClipCursor(null);

    /// <summary>开启了限制且游戏在前台时，若当前限制与客户区不一致则重新设置。</summary>
    private void RefreshCursorClip()
    {
        lock (_clipLock)
        {
            if (!_clipEnabled || User32.GetForegroundWindow() != Handle
                              || !WindowGeometry.TryGetClientScreenRect(Handle, out var client)
                              || !User32.GetClipCursor(out var current))
            {
                return;
            }

            if (current.Left != client.Left || current.Top != client.Top || current.Right != client.Right
                || current.Bottom != client.Bottom)
            {
                ApplyClip();
            }
        }
    }

    /// <summary>把指针限制在客户区内；游戏不在前台或已最小化时不限制。</summary>
    private unsafe void ApplyClip()
    {
        if (User32.GetForegroundWindow() != Handle || User32.IsIconic(Handle)
                                                   || !WindowGeometry.TryGetClientScreenRect(Handle, out var rect))
        {
            return;
        }

        User32.ClipCursor(&rect);
    }
}
