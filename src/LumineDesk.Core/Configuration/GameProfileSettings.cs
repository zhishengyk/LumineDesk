namespace LumineDesk.Core.Configuration;

/// <summary>
/// 单个游戏的配置（原版 <c>config.json</c> 的 <c>games.&lt;name&gt;</c>），未填写的项使用全局默认值。
/// </summary>
public sealed class GameProfileSettings
{
    /// <summary>任务指令，覆盖 <see cref="AppSettings.DefaultInstruction"/>。</summary>
    public string? Instruction { get; set; }

    /// <summary>游戏进程名（如 YuanShen.exe），用于自动匹配窗口。</summary>
    public string? ProcessName { get; set; }

    /// <summary>同一游戏其他版本的窗口进程名。保留 ProcessName 作为主要进程。</summary>
    public List<string>? ProcessAliases { get; set; }

    /// <summary>按完整文件名识别游戏窗口，避免空进程名或启动器误匹配。</summary>
    public bool MatchesProcess(string name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (string.Equals(ProcessName, name, StringComparison.OrdinalIgnoreCase)
            || ProcessAliases?.Contains(name, StringComparer.OrdinalIgnoreCase) == true);

    /// <summary>批次交接时松开的按键（协议按键名，如 "W"），覆盖全局默认值。</summary>
    public List<string>? HandoffReleaseKeys { get; set; }

    /// <summary>按键语义表（协议按键名 → continuous / pulse / …）。</summary>
    public Dictionary<string, string>? ActionProfile { get; set; }

    /// <summary>模型与助手共用的禁止点击区域。未配置时不读取指针位置。</summary>
    public List<ClickRegion>? BlockedClickRegions { get; set; }
}

/// <summary>客户区千分比矩形，左上包含、右下不包含。</summary>
/// <param name="Left">左边界。</param>
/// <param name="Top">上边界。</param>
/// <param name="Right">右边界。</param>
/// <param name="Bottom">下边界。</param>
public sealed record ClickRegion(int Left, int Top, int Right, int Bottom)
{
    /// <summary>无效的边界必须在会话开始前报错，不能静默跳过。</summary>
    public bool IsValid() => Left >= 0 && Top >= 0 && Right <= 1000 && Bottom <= 1000 && Left < Right && Top < Bottom;

    /// <summary>检查实际指针位置是否落在此区域。</summary>
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}
