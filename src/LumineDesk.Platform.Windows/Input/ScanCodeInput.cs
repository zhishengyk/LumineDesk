using System.Collections.Frozen;
using LumineDesk.Core.Ports;
using LumineDesk.Platform.Windows.Native;
using LumineDesk.Platform.Windows.Window;

namespace LumineDesk.Platform.Windows.Input;

/// <summary>
/// 扫描码键盘与相对鼠标输入（原版 <c>windows_input.py</c>，改编自 PyDirectInput）。
/// 每次调用只发送一个事件，保持事件顺序；相对移动在关闭指针精确度、速度为 10 时，按发送给系统的 1 单位对应 1 物理像素处理。
/// 真实游戏先按所在显示器的 DPI 换算模型位移，累计值由会话的动作线程独占。
/// </summary>
public sealed class ScanCodeInput : IInputSink
{
    /// <summary>扩展键偏移，扫描码大于等于该值时带 KEYEVENTF_EXTENDEDKEY。</summary>
    private const int ExtendedKeyOffset = 1024;

    /// <summary>KEYEVENTF_EXTENDEDKEY。</summary>
    private const uint KeyEventExtendedKey = 0x0001;

    /// <summary>KEYEVENTF_KEYUP。</summary>
    private const uint KeyEventKeyUp = 0x0002;

    /// <summary>KEYEVENTF_SCANCODE。</summary>
    private const uint KeyEventScanCode = 0x0008;

    /// <summary>MOUSEEVENTF_MOVE。</summary>
    private const uint MouseEventMove = 0x0001;

    /// <summary>MOUSEEVENTF_WHEEL。</summary>
    private const uint MouseEventWheel = 0x0800;

    /// <summary>滚轮一格的值。</summary>
    private const int WheelDelta = 120;

    /// <summary>VK_CAPITAL。</summary>
    private const int VirtualKeyCapital = 0x14;

    /// <summary>MAPVK_VK_TO_VSC。</summary>
    private const uint MapVirtualKeyToScanCode = 0;

    /// <summary>鼠标键的按下和松开标志（原版 MOUSE_BUTTON_FLAGS 与 MOUSE_BUTTON_MAPPING）。</summary>
    private static readonly FrozenDictionary<string, (uint Down, uint Up)> MouseButtons = new Dictionary<string, (uint, uint)>
    {
        ["LMB"] = (0x0002, 0x0004),
        ["MMB"] = (0x0020, 0x0040),
        ["RMB"] = (0x0008, 0x0010),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>方向键：扫描码随硬件不同，按虚拟键查找，并总是带扩展键标志。</summary>
    private static readonly string[] ArrowKeys = ["up", "left", "down", "right"];

    /// <summary>扫描码表（原版 KEYBOARD_MAPPING 原样照搬）。</summary>
    private static readonly FrozenDictionary<string, int> KeyboardMapping = CreateKeyboardMapping();

    /// <summary>移动时读取游戏当前所在显示器的 DPI，支持运行中跨屏。</summary>
    private readonly Func<int> _getDpi;

    /// <summary>发送已换算的相对位移，测试时可替换为记录器。</summary>
    private readonly Func<int, int, bool> _sendMove;

    /// <summary>原生 720p 窗口下，系统指针可见时按窗口比例移动。1080p 不查询指针。</summary>
    private readonly Func<bool>? _scalePointer;

    /// <summary>上一次成功发送时的比例分子。</summary>
    private int _lastScale;

    /// <summary>同一比例下横向累计位移的分子。</summary>
    private long _totalX;

    /// <summary>同一比例下纵向累计位移的分子。</summary>
    private long _totalY;

    /// <summary>无目标窗口的底层冒烟测试直接使用系统移动单位。</summary>
    public ScanCodeInput() : this(static () => WindowGeometry.DefaultDpi, SendMove) { }

    /// <summary>绑定本次会话的游戏窗口，不依赖主窗口或鼠标指针所在屏幕。</summary>
    internal ScanCodeInput(Win32GameWindow window)
        : this(() => WindowGeometry.GetMonitorDpi(window.Handle), SendMove, window.Is720p ? IsCursorVisible : null) { }

    /// <summary>注入 DPI 来源和位移发送方法，便于在不操作桌面鼠标的情况下验证换算。</summary>
    internal ScanCodeInput(Func<int> getDpi, Func<int, int, bool> sendMove, Func<bool>? scalePointer = null)
    {
        _getDpi = getDpi;
        _sendMove = sendMove;
        _scalePointer = scalePointer;
    }

    /// <summary>隐藏指针通常对应视角控制，读取失败时也保留原版灵敏度。</summary>
    private static unsafe bool IsCursorVisible()
    {
        var info = new CursorInfo { Size = (uint)sizeof(CursorInfo) };
        return User32.GetCursorInfo(ref info) && (info.Flags & User32.CursorShowing) != 0 && info.Cursor != 0;
    }

    /// <inheritdoc />
    public bool SetKey(string key, bool pressed)
    {
        if (MouseButtons.TryGetValue(key, out var flags))
        {
            return SendMouse(0, 0, 0, pressed ? flags.Down : flags.Up);
        }

        key = key.ToLowerInvariant();
        if (!KeyboardMapping.TryGetValue(key, out var scanCode))
        {
            return false;
        }

        var keyFlags = KeyEventScanCode | (pressed ? 0 : KeyEventKeyUp);
        if (scanCode >= ExtendedKeyOffset)
        {
            scanCode -= ExtendedKeyOffset;
            keyFlags |= KeyEventExtendedKey;
        }

        if (ArrowKeys.Contains(key))
        {
            keyFlags |= KeyEventExtendedKey;
        }

        var input = new InputRecord
        {
            Type = User32.InputKeyboard,
            Keyboard = new KeyboardInput { ScanCode = (ushort)scanCode, Flags = keyFlags },
        };
        return Send(ref input);
    }

    /// <inheritdoc />
    public bool MoveRelative(int dx, int dy)
    {
        // 720p 菜单指针位移是 1080p 的 2/3。与 DPI 合并后只取整一次，视角控制仍用原比例。
        var scale = _getDpi() * (_scalePointer?.Invoke() == true ? 2 : 3);
        const int baseline = WindowGeometry.DefaultDpi * 3;
        // 同一比例下取累计值之差，避免六个切片分别截断小数。
        var previousX = scale == _lastScale ? _totalX : 0;
        var previousY = scale == _lastScale ? _totalY : 0;
        var nextX = previousX + (long)dx * scale;
        var nextY = previousY + (long)dy * scale;
        var moveX = (int)(nextX / baseline - previousX / baseline);
        var moveY = (int)(nextY / baseline - previousY / baseline);
        if (!_sendMove(moveX, moveY))
        {
            return false;
        }

        // 系统接受后才记入累计量，失败的输入不能影响下一次取整。
        _lastScale = scale;
        _totalX = nextX;
        _totalY = nextY;
        return true;
    }

    /// <summary>仅相对移动使用 DPI 换算，鼠标按键和滚轮仍直接发送。</summary>
    private static bool SendMove(int dx, int dy) => SendMouse(dx, dy, 0, MouseEventMove);

    /// <summary>滚轮，clicks 为格数（原版 scroll(clicks) 乘以 120）。</summary>
    public bool Scroll(int clicks) => SendMouse(0, 0, clicks * WheelDelta, MouseEventWheel);

    /// <summary>由前台游戏窗口校验物理像素位置后调用，在虚拟桌面中定位至像素中心。</summary>
    internal static bool MoveToPoint(int x, int y)
    {
        var width = User32.GetSystemMetrics(78);
        var height = User32.GetSystemMetrics(79);
        x -= User32.GetSystemMetrics(76);
        y -= User32.GetSystemMetrics(77);
        if (x < 0 || y < 0 || x >= width || y >= height) return false;
        const uint absoluteVirtual = 0x8000 | 0x4000;
        return SendMouse((int)((2L * x + 1) * 32768 / width), (int)((2L * y + 1) * 32768 / height),
            0, MouseEventMove | absoluteVirtual);
    }

    /// <inheritdoc />
    public bool IsCapsLockOn() => (User32.GetKeyState(VirtualKeyCapital) & 1) != 0;

    /// <summary>是否认识该按键名（测试用）。</summary>
    internal static bool IsKnown(string key) => MouseButtons.ContainsKey(key) || KeyboardMapping.ContainsKey(key.ToLowerInvariant());

    /// <summary>发送一个鼠标事件。</summary>
    private static bool SendMouse(int dx, int dy, int data, uint flags)
    {
        var input = new InputRecord
        {
            Type = User32.InputMouse,
            Mouse = new MouseInput { Dx = dx, Dy = dy, MouseData = data, Flags = flags },
        };
        return Send(ref input);
    }

    /// <summary>发送一个事件，返回 Windows 是否接受。</summary>
    private static unsafe bool Send(ref InputRecord input)
    {
        fixed (InputRecord* pointer = &input)
        {
            return User32.SendInput(1, pointer, sizeof(InputRecord)) == 1;
        }
    }

    /// <summary>构造扫描码表。</summary>
    private static FrozenDictionary<string, int> CreateKeyboardMapping()
    {
        const int e = ExtendedKeyOffset;
        var map = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["escape"] = 0x01, ["esc"] = 0x01,
            ["f1"] = 0x3B, ["f2"] = 0x3C, ["f3"] = 0x3D, ["f4"] = 0x3E, ["f5"] = 0x3F, ["f6"] = 0x40,
            ["f7"] = 0x41, ["f8"] = 0x42, ["f9"] = 0x43, ["f10"] = 0x44, ["f11"] = 0x57, ["f12"] = 0x58,
            ["printscreen"] = 0x37 + e, ["prntscrn"] = 0x37 + e, ["prtsc"] = 0x37 + e, ["prtscr"] = 0x37 + e,
            ["scrolllock"] = 0x46, ["pause"] = 0xC5,
            ["`"] = 0x29, ["1"] = 0x02, ["2"] = 0x03, ["3"] = 0x04, ["4"] = 0x05, ["5"] = 0x06, ["6"] = 0x07,
            ["7"] = 0x08, ["8"] = 0x09, ["9"] = 0x0A, ["0"] = 0x0B, ["-"] = 0x0C, ["="] = 0x0D,
            ["backspace"] = 0x0E, ["insert"] = 0x52 + e, ["home"] = 0x47 + e, ["pageup"] = 0x49 + e,
            ["pagedown"] = 0x51 + e,
            // 小键盘
            ["numlock"] = 0x45, ["divide"] = 0x35 + e, ["multiply"] = 0x37, ["subtract"] = 0x4A, ["add"] = 0x4E,
            ["decimal"] = 0x53, ["numpadenter"] = 0x1C + e,
            ["numpad1"] = 0x4F, ["numpad2"] = 0x50, ["numpad3"] = 0x51, ["numpad4"] = 0x4B, ["numpad5"] = 0x4C,
            ["numpad6"] = 0x4D, ["numpad7"] = 0x47, ["numpad8"] = 0x48, ["numpad9"] = 0x49, ["numpad0"] = 0x52,
            // 主键区
            ["tab"] = 0x0F, ["q"] = 0x10, ["w"] = 0x11, ["e"] = 0x12, ["r"] = 0x13, ["t"] = 0x14, ["y"] = 0x15,
            ["u"] = 0x16, ["i"] = 0x17, ["o"] = 0x18, ["p"] = 0x19, ["["] = 0x1A, ["]"] = 0x1B, ["\\"] = 0x2B,
            ["del"] = 0x53 + e, ["delete"] = 0x53 + e, ["end"] = 0x4F + e, ["capslock"] = 0x3A,
            ["a"] = 0x1E, ["s"] = 0x1F, ["d"] = 0x20, ["f"] = 0x21, ["g"] = 0x22, ["h"] = 0x23, ["j"] = 0x24,
            ["k"] = 0x25, ["l"] = 0x26, [";"] = 0x27, ["'"] = 0x28, ["enter"] = 0x1C, ["return"] = 0x1C,
            ["shift"] = 0x2A, ["shiftleft"] = 0x2A,
            ["z"] = 0x2C, ["x"] = 0x2D, ["c"] = 0x2E, ["v"] = 0x2F, ["b"] = 0x30, ["n"] = 0x31, ["m"] = 0x32,
            [","] = 0x33, ["."] = 0x34, ["/"] = 0x35, ["shiftright"] = 0x36,
            ["ctrl"] = 0x1D, ["ctrlleft"] = 0x1D, ["win"] = 0x5B + e, ["winleft"] = 0x5B + e,
            ["alt"] = 0x38, ["altleft"] = 0x38, [" "] = 0x39, ["space"] = 0x39, ["altright"] = 0x38 + e,
            ["winright"] = 0x5C + e, ["apps"] = 0x5D + e, ["ctrlright"] = 0x1D + e,
            // 方向键的扫描码随硬件不同，按虚拟键查找。
            ["up"] = (int)User32.MapVirtualKey(0x26, MapVirtualKeyToScanCode),
            ["left"] = (int)User32.MapVirtualKey(0x25, MapVirtualKeyToScanCode),
            ["down"] = (int)User32.MapVirtualKey(0x28, MapVirtualKeyToScanCode),
            ["right"] = (int)User32.MapVirtualKey(0x27, MapVirtualKeyToScanCode),
        };
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
