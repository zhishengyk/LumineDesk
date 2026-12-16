namespace LumineDesk.Core.Configuration;

/// <summary>
/// 一次运行实际使用的游戏配置，已完成默认值合并与按键名规范化。
/// </summary>
/// <param name="Game">提示词名。</param>
/// <param name="Instruction">任务指令。</param>
/// <param name="ProcessName">游戏进程名，可能为空。</param>
/// <param name="HandoffReleaseKeys">批次交接时松开的规范按键名。</param>
/// <param name="ActionProfile">规范按键名 → 动作语义。</param>
/// <param name="Continuity">动作交接设置。</param>
public sealed record ResolvedGameConfig(
    string Game,
    string Instruction,
    string? ProcessName,
    IReadOnlySet<string> HandoffReleaseKeys,
    IReadOnlyDictionary<string, ActionKind> ActionProfile,
    ContinuitySettings Continuity)
{
    /// <summary>启动时冻结的指针保护区域。</summary>
    public IReadOnlyList<ClickRegion> BlockedClickRegions { get; init; } = [];
}
