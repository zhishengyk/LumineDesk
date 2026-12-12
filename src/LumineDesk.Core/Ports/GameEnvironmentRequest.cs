using LumineDesk.Core.Configuration;

namespace LumineDesk.Core.Ports;

/// <summary>
/// 创建游戏环境的参数。
/// </summary>
/// <param name="WindowHandle">选中的游戏窗口句柄。</param>
/// <param name="CaptureMode">截图方式。</param>
/// <param name="TakeoverPauseSeconds">人手接管后空闲多久恢复（秒），0 表示不检测。</param>
/// <param name="Simulated">
/// 是否创建模拟环境（调试用）：画面由程序生成，输入不发送，窗口始终在前台。
/// 此时 <paramref name="WindowHandle"/> 可以为 0 或任意窗口，只用于遮罩定位。
/// </param>
/// <param name="JpegQuality">截图编码质量（1～100）。</param>
public sealed record GameEnvironmentRequest(nint WindowHandle, CaptureMode CaptureMode, double TakeoverPauseSeconds,
    bool Simulated = false, int JpegQuality = CaptureSettings.DefaultJpegQuality);
