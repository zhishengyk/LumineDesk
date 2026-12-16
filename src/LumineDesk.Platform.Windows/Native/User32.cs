using System.Runtime.InteropServices;

namespace LumineDesk.Platform.Windows.Native;

/// <summary>user32.dll。</summary>
internal static partial class User32
{
    /// <summary>SW_RESTORE。</summary>
    public const int SwRestore = 9;

    /// <summary>INPUT_MOUSE。</summary>
    public const uint InputMouse = 0;

    /// <summary>INPUT_KEYBOARD。</summary>
    public const uint InputKeyboard = 1;

    /// <summary>CURSOR_SHOWING。</summary>
    public const uint CursorShowing = 0x1;

    /// <summary>DI_NORMAL。</summary>
    public const uint DiNormal = 0x3;

    /// <summary>GWL_EXSTYLE。</summary>
    public const int GwlExStyle = -20;

    /// <summary>WS_EX_TOOLWINDOW。</summary>
    public const long WsExToolWindow = 0x80;

    /// <summary>WS_EX_TRANSPARENT：鼠标点击穿透。</summary>
    public const long WsExTransparent = 0x20;

    /// <summary>WS_EX_LAYERED。</summary>
    public const long WsExLayered = 0x80000;

    /// <summary>WS_EX_NOACTIVATE：不抢焦点。</summary>
    public const long WsExNoActivate = 0x08000000;

    /// <summary>HWND_TOPMOST。</summary>
    public const nint HwndTopmost = -1;

    /// <summary>HWND_NOTOPMOST。</summary>
    public const nint HwndNoTopmost = -2;

    /// <summary>SWP_NOSIZE。</summary>
    public const uint SwpNoSize = 0x1;

    /// <summary>SWP_NOACTIVATE。</summary>
    public const uint SwpNoActivate = 0x10;

    /// <summary>SWP_NOOWNERZORDER。</summary>
    public const uint SwpNoOwnerZOrder = 0x200;

    /// <summary>SM_XVIRTUALSCREEN（之后依次为 Y、CX、CY）。</summary>
    public const int SmXVirtualScreen = 76;

    /// <summary>MONITOR_DEFAULTTONEAREST，窗口完全移出屏幕时取最近的显示器。</summary>
    public const uint MonitorDefaultToNearest = 2;

    /// <summary>设置窗口长整型属性。</summary>
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static partial nint SetWindowLongPtr(nint window, int index, nint value);

    /// <summary>设置窗口位置和 Z 序。</summary>
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    /// <summary>系统度量。</summary>
    [LibraryImport("user32.dll")]
    public static partial int GetSystemMetrics(int index);

    /// <summary>EnumWindows 回调。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint parameter);

    /// <summary>窗口是否存在。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindow(nint window);

    /// <summary>窗口是否可见。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint window);

    /// <summary>窗口是否最小化。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsIconic(nint window);

    /// <summary>前台窗口。</summary>
    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    /// <summary>请求切到前台。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint window);

    /// <summary>显示窗口。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShowWindow(nint window, int command);

    /// <summary>FLASHW_TRAY：闪烁任务栏按钮。</summary>
    public const uint FlashTray = 0x2;

    /// <summary>FLASHW_TIMERNOFG：一直闪烁到窗口回到前台。</summary>
    public const uint FlashTimerNoForeground = 0xC;

    /// <summary>闪烁窗口的任务栏按钮，不抢焦点。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FlashWindowEx(in FlashInfo info);

    /// <summary>标题长度。</summary>
    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextLengthW")]
    public static partial int GetWindowTextLength(nint window);

    /// <summary>标题。</summary>
    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW")]
    public static unsafe partial int GetWindowText(nint window, char* buffer, int maxCount);

    /// <summary>类名。</summary>
    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    public static unsafe partial int GetClassName(nint window, char* buffer, int maxCount);

    /// <summary>所属进程。</summary>
    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    /// <summary>扩展样式。</summary>
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static partial nint GetWindowLongPtr(nint window, int index);

    /// <summary>客户区（客户区坐标）。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetClientRect(nint window, out Rect rect);

    /// <summary>窗口矩形（含不可见边框）。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetWindowRect(nint window, out Rect rect);

    /// <summary>客户区坐标转屏幕坐标。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ClientToScreen(nint window, ref Point point);

    /// <summary>限制指针范围，传 null 解除。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool ClipCursor(Rect* rect);

    /// <summary>当前的指针范围。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetClipCursor(out Rect rect);

    /// <summary>指针的屏幕坐标。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(out Point point);

    /// <summary>检查目标游戏坐标是否被其他窗口覆盖。</summary>
    [LibraryImport("user32.dll")]
    public static partial nint WindowFromPoint(Point point);

    /// <summary>获取与窗口重叠面积最大的显示器。</summary>
    [LibraryImport("user32.dll")]
    public static partial nint MonitorFromWindow(nint window, uint flags);

    /// <summary>窗口的 DPI。</summary>
    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(nint window);

    /// <summary>窗口的 DPI 感知上下文。</summary>
    [LibraryImport("user32.dll")]
    public static partial nint GetWindowDpiAwarenessContext(nint window);

    /// <summary>DPI 感知上下文对应的感知级别（0 为不感知）。</summary>
    [LibraryImport("user32.dll")]
    public static partial int GetAwarenessFromDpiAwarenessContext(nint context);

    /// <summary>设置当前线程的 DPI 感知上下文，返回原值。</summary>
    [LibraryImport("user32.dll")]
    public static partial nint SetThreadDpiAwarenessContext(nint context);

    /// <summary>发送输入。</summary>
    [LibraryImport("user32.dll", SetLastError = true)]
    public static unsafe partial uint SendInput(uint count, InputRecord* inputs, int size);

    /// <summary>虚拟键码转扫描码。</summary>
    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    public static partial uint MapVirtualKey(uint code, uint mapType);

    /// <summary>按键状态（含切换状态）。</summary>
    [LibraryImport("user32.dll")]
    public static partial short GetKeyState(int virtualKey);

    /// <summary>按键的实时状态。</summary>
    [LibraryImport("user32.dll")]
    public static partial short GetAsyncKeyState(int virtualKey);

    /// <summary>读写系统参数（数组参数）。</summary>
    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool SystemParametersInfo(uint action, uint param, void* value, uint winIni);

    /// <summary>安装钩子。</summary>
    [LibraryImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    public static partial nint SetWindowsHookEx(int hookId, nint callback, nint module, uint threadId);

    /// <summary>卸载钩子。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnhookWindowsHookEx(nint hook);

    /// <summary>传给下一个钩子。</summary>
    [LibraryImport("user32.dll")]
    public static partial nint CallNextHookEx(nint hook, int code, nuint wParam, nint lParam);

    /// <summary>取消息。</summary>
    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    public static partial int GetMessage(out Message message, nint window, uint filterMin, uint filterMax);

    /// <summary>查看消息（用于创建消息队列）。</summary>
    [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PeekMessage(out Message message, nint window, uint filterMin, uint filterMax, uint remove);

    /// <summary>向线程投递消息。</summary>
    [LibraryImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PostThreadMessage(uint threadId, uint message, nuint wParam, nint lParam);

    /// <summary>指针信息。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorInfo(ref CursorInfo info);

    /// <summary>指针的热点和位图。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetIconInfo(nint icon, out IconInfo info);

    /// <summary>绘制指针或图标。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DrawIconEx(nint dc, int x, int y, nint icon, int width, int height, uint step, nint brush, uint flags);

    /// <summary>窗口客户区的 DC。</summary>
    [LibraryImport("user32.dll")]
    public static partial nint GetDC(nint window);

    /// <summary>释放 DC。</summary>
    [LibraryImport("user32.dll")]
    public static partial int ReleaseDC(nint window, nint dc);

    /// <summary>
    /// 取得 DWM 为窗口保存的共享表面（未公开的 API，BGI 的 DwmGetDxSharedSurface 模式）。
    /// </summary>
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DwmGetDxSharedSurface(nint window, out nint surface, out long adapterLuid, out uint format,
        out uint presentFlags, out ulong updateId);

    /// <summary>安装 WinEvent 钩子。</summary>
    [LibraryImport("user32.dll")]
    public static partial nint SetWinEventHook(uint eventMin, uint eventMax, nint module, nint callback, uint processId, uint threadId,
        uint flags);

    /// <summary>卸载 WinEvent 钩子。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnhookWinEvent(nint hook);
}
