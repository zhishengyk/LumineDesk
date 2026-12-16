namespace LumineDesk.Core.Ports;

/// <summary>
/// 游戏窗口（Platform 实现）。只报告窗口状态和执行窗口操作，不做业务决策。
/// </summary>
public interface IGameWindow
{
    /// <summary>窗口句柄。</summary>
    nint Handle { get; }

    /// <summary>窗口标题，用于错误信息。</summary>
    string Title { get; }

    /// <summary>
    /// 检查窗口是否仍可用：返回 null 表示正常，否则返回错误原因（窗口已关闭、客户区尺寸变化等）。
    /// </summary>
    string? Validate();

    /// <summary>窗口是否最小化。</summary>
    bool IsMinimized();

    /// <summary>当前前台窗口句柄。</summary>
    nint GetForegroundWindow();

    /// <summary>还原最小化的窗口。</summary>
    void Restore();

    /// <summary>请求把窗口切到前台（异步生效，调用方需要等待确认）。失败时不抛异常。</summary>
    void RequestForeground();

    /// <summary>开启或解除把鼠标限制在客户区内（ClipCursor）。</summary>
    void SetCursorClip(bool enabled);

    /// <summary>在前台游戏客户区定位或复核可见指针，坐标为千分比。未实现的平台拒绝。</summary>
    bool TryPoint(int x, int y, bool verifyOnly) => false;

    /// <summary>读取前台游戏客户区内的实际指针位置（千分比）。不可核实时返回空。</summary>
    (int X, int Y)? CursorPosition() => null;
}
