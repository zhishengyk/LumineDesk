using LumineDesk.Core.Protocol;

namespace LumineDesk.Core.Configuration;

/// <summary>
/// 合并全局与单个游戏的配置（原版 <c>apply_config</c>）：界面输入 &gt; games.&lt;game&gt; &gt; 全局默认值。
/// </summary>
public static class GameConfigResolver
{
    /// <summary>
    /// 解析一个游戏的最终配置。
    /// </summary>
    /// <param name="settings">全部设置。</param>
    /// <param name="game">提示词名。</param>
    /// <param name="instructionOverride">界面上填写的指令，为空时使用配置。</param>
    /// <exception cref="ArgumentException">配置不合法。</exception>
    public static ResolvedGameConfig Resolve(AppSettings settings, string game, string? instructionOverride = null)
    {
        settings.Games.TryGetValue(game, out var profile);

        var instruction = instructionOverride ?? profile?.Instruction ?? settings.DefaultInstruction;
        if (string.IsNullOrWhiteSpace(instruction))
        {
            throw new ArgumentException("instruction must be a non-empty string");
        }

        var processName = profile?.ProcessName?.Trim();
        var releaseKeys = ParseKeys(profile?.HandoffReleaseKeys ?? settings.DefaultHandoffReleaseKeys);
        var actionProfile = ActionProfile.Parse(profile?.ActionProfile);
        var continuity = settings.ActionContinuity.Validate();
        var regions = profile?.BlockedClickRegions?.ToArray() ?? [];
        if (regions.Any(region => region is null || !region.IsValid()))
            throw new ArgumentException("blocked_click_regions requires ordered bounds in 0..1000");
        return new ResolvedGameConfig(game, instruction, string.IsNullOrEmpty(processName) ? null : processName,
            releaseKeys, actionProfile, continuity) { BlockedClickRegions = regions };
    }

    /// <summary>把协议按键名列表规范化为集合。</summary>
    private static IReadOnlySet<string> ParseKeys(IEnumerable<string> names)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!KeyNames.TryCanonical(name, out var key))
            {
                throw new ArgumentException($"handoff_release_keys has an unsupported key: '{name}'");
            }

            keys.Add(key);
        }

        return keys;
    }
}
