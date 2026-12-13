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
}
