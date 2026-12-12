using LumineDesk.Core.Ports;
using LumineDesk.Platform.Windows.Native;

namespace LumineDesk.Platform.Windows.Window;

/// <summary>
/// 窗口几何信息。进程使用 PerMonitorV2 时，这些坐标都是物理像素。
/// </summary>
internal static class WindowGeometry
{
    /// <summary>DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2。</summary>
    public const nint PerMonitorAwareV2 = -4;

    /// <summary>Windows 在 100% 显示缩放下的基准 DPI。</summary>
    public const int DefaultDpi = 96;

    /// <summary>与 BGI 的游戏窗口一致，取所在显示器的纵向有效 DPI。游戏自身不感知 DPI 时窗口 DPI 可能始终为 96。</summary>
    public static int GetMonitorDpi(nint window)
    {
        var monitor = User32.MonitorFromWindow(window, User32.MonitorDefaultToNearest);
        if (monitor != 0 && ShCore.GetDpiForMonitor(monitor, ShCore.EffectiveDpi, out _, out var dpiY) == 0 && dpiY > 0)
        {
            return (int)dpiY;
        }

        // 显示器切换过程中查询可能失败，优先保留窗口自身报告的缩放比例。
        var dpi = User32.GetDpiForWindow(window);
        return dpi > 0 ? (int)dpi : DefaultDpi;
    }

    /// <summary>
    /// 客户区在屏幕上的矩形。窗口不存在或已最小化时返回 false。
    /// </summary>
    public static bool TryGetClientScreenRect(nint window, out Rect rect)
    {
        rect = default;
        if (!User32.GetClientRect(window, out var client))
        {
            return false;
        }

        var origin = new Point();
        if (!User32.ClientToScreen(window, ref origin))
        {
            return false;
        }

        rect = new Rect(origin.X, origin.Y, origin.X + client.Width, origin.Y + client.Height);
        return true;
    }

    /// <summary>窗口可见部分（不含阴影）的屏幕矩形，即 WGC 截到的范围。</summary>
    public static unsafe bool TryGetFrameBounds(nint window, out Rect rect)
    {
        Rect bounds;
        var result = DwmApi.DwmGetWindowAttribute(window, DwmApi.ExtendedFrameBounds, &bounds, sizeof(Rect));
        rect = bounds;
        return result == 0;
    }

    /// <summary>
    /// 从一次读取中取得尺寸和校验结果，避免窗口调整时列表显示与实际校验不一致。
    /// </summary>
    public static string? CheckClientSize(nint window, out (int Width, int Height) size,
        (int Width, int Height)? initialSize = null)
    {
        size = default;
        if (User32.IsIconic(window))
        {
            // 会话中暂时最小化时仍由原有的焦点恢复逻辑处理。
            return initialSize.HasValue ? null : "The window is minimized; restore it to check its size";
        }

        if (!TryGetClientScreenRect(window, out var rect))
        {
            return "Cannot read the game window client area";
        }

        size = (rect.Width, rect.Height);
        var error = ValidateSize(size, initialSize);
        return error is null ? null : $"{error} (DPI {GetMonitorDpi(window)})";
    }

    /// <summary>启动时接受两种尺寸，运行中按初始尺寸校验，避免旧画面的动作落到新窗口上。</summary>
    internal static string? ValidateSize((int Width, int Height) size, (int Width, int Height)? initialSize)
    {
        if (initialSize is { } initial && initial != size)
        {
            return $"The game window changed from {initial.Width}x{initial.Height} to {size.Width}x{size.Height}";
        }

        return GameWindowInfo.IsSupportedSize(size.Width, size.Height)
            ? null
            : $"The game window client area is {size.Width}x{size.Height} physical pixels; use 1280x720 or 1920x1080";
    }

    /// <summary>窗口是否不感知 DPI（被系统拉伸显示）。</summary>
    public static bool IsDpiUnaware(nint window)
    {
        var context = User32.GetWindowDpiAwarenessContext(window);
        return context != 0 && User32.GetAwarenessFromDpiAwarenessContext(context) == 0;
    }

    /// <summary>窗口标题。</summary>
    public static unsafe string GetTitle(nint window)
    {
        var length = User32.GetWindowTextLength(window);
        if (length <= 0)
        {
            return string.Empty;
        }

        var buffer = stackalloc char[length + 1];
        var copied = User32.GetWindowText(window, buffer, length + 1);
        return new string(buffer, 0, copied);
    }

    /// <summary>窗口类名。</summary>
    public static unsafe string GetClassName(nint window)
    {
        var buffer = stackalloc char[256];
        var copied = User32.GetClassName(window, buffer, 256);
        return copied > 0 ? new string(buffer, 0, copied) : string.Empty;
    }

    /// <summary>
    /// 在 PerMonitorV2 上下文中执行，保证读到的坐标是物理像素（与进程清单的设置无关）。
    /// </summary>
    public static T InPhysicalPixels<T>(Func<T> action)
    {
        var previous = User32.SetThreadDpiAwarenessContext(PerMonitorAwareV2);
        try
        {
            return action();
        }
        finally
        {
            if (previous != 0)
            {
                User32.SetThreadDpiAwarenessContext(previous);
            }
        }
    }
}
