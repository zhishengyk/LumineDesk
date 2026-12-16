using LumineDesk.Core.Configuration;
using LumineDesk.Core.Protocol;

namespace LumineDesk.Core.Agent;

/// <summary>
/// <see cref="GameController"/> 的时间参数，默认值与原版 <c>game_env.py</c> 相同。测试时可以缩短。
/// </summary>
public sealed record GameControllerOptions
{
    /// <summary>启用后所有自动输入在按下鼠标前统一检查这些客户区矩形。</summary>
    public IReadOnlyList<ClickRegion> BlockedClickRegions { get; init; } = [];

    /// <summary>单个动作切片时长（秒），原版 1/30。</summary>
    public double ActionDurationSeconds { get; init; } = ActionTiming.SliceSeconds;

    /// <summary>帧龄超过该值视为陈旧（原版 <c>MAX_FRAME_AGE_SECONDS</c> = 2）。</summary>
    public double MaxFrameAgeSeconds { get; init; } = 2.0;

    /// <summary>等待首帧的超时（秒），原版 10。</summary>
    public double FirstFrameTimeoutSeconds { get; init; } = 10.0;

    /// <summary>自动聚焦后等待生效的时长（秒），原版 2。</summary>
    public double RefocusSeconds { get; init; } = 2.0;

    /// <summary>失焦后等待用户切回的时长（秒），原版 10，超时报错。</summary>
    public double FocusWaitSeconds { get; init; } = 10.0;
}
