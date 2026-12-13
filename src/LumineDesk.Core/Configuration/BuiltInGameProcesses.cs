using System.Collections.Frozen;

namespace LumineDesk.Core.Configuration;

/// <summary>
/// 论文评测游戏的窗口进程名，用于优先显示和自动选择；完整清单与核对来源见 docs/design/game-processes.md。
/// 此表独立于用户设置和提示词配置，已有设置文件也能获得新增的窗口识别规则。
/// </summary>
public static class BuiltInGameProcesses
{
    /// <summary>游戏本体进程名的只读集合，按完整文件名匹配、忽略大小写。</summary>
    public static IReadOnlySet<string> Names { get; } = new[]
    {
        // 四款重点评测游戏；往日之影和魔兽世界怀旧服分别沿用对应本体或怀旧服进程。
        "Cyberpunk2077.exe", // 赛博朋克 2077（含往日之影）。
        "Spider-Man2.exe", // 漫威蜘蛛侠 2。
        "YuanShen.exe", // 原神国服。
        "GenshinImpact.exe", // 原神国际服。
        "Wow.exe", // 魔兽世界正式服、无限服。
        "WowClassic.exe", // 魔兽世界怀旧服（含熊猫人之谜）。

        // 其他域内游戏，以及核心能力评测和正文中补充的游戏。
        "ACOdyssey.exe", // 刺客信条：奥德赛。
        "GoW.exe", // 战神（2018）。
        "witcher3.exe", // 巫师 3，DX11 / DX12 使用相同文件名。
        "ff7remake_.exe", // 最终幻想 VII 重制版，承载游戏窗口的进程名带下划线。
        "HogwartsLegacy.exe", // 霍格沃茨之遗。
        "P5R.exe", // 女神异闻录 5 皇家版。
        "b1-Win64-Shipping.exe", // 黑神话：悟空，实际游戏进程。
        "MonsterHunterWorld.exe", // 怪物猎人：世界（含冰原）。
        "Diablo IV.exe", // 暗黑破坏神 IV。
        "Terraria.exe", // 泰拉瑞亚；共享 dotnet.exe 宿主的 tModLoader 窗口仍需手动选择。
        "VampireSurvivors.exe", // 吸血鬼幸存者。
        "NMS.exe", // 无人深空。
        "DS2.exe", // 死亡搁浅 2。
        "ForzaHorizon5.exe", // 极限竞速：地平线 5。
        "FallGuys_client_game.exe", // 糖豆人，承载 Unity 游戏窗口的进程。
        "VolcanoPrincess.exe", // 火山的女儿。
        "WatchDogs2.exe", // 看门狗 2。
        "cs2.exe", // Counter-Strike 2。

        // 域外游戏；资料片、启动器和运行时宿主不另造通用进程名。
        "StarRail.exe", // 崩坏：星穹铁道，国服和国际服相同。
        "Client-Win64-Shipping.exe", // 鸣潮，实际游戏进程。
        "Endfield.exe", // 明日方舟：终末地。
        "ZenlessZoneZero.exe", // 绝区零。
        "NGR-Win64-Shipping.exe", // 王者荣耀世界。
        "X6Game-Win64-Shipping.exe", // 无限暖暖。
        "NRC-Win64-Shipping.exe", // 洛克王国：世界。
        "DSClient.exe", // 龙之剑：觉醒。
        "ffxvi.exe", // 最终幻想 XVI。
        "Borderlands3.exe", // 无主之地 3。
        "RoboCop-Win64-Shipping.exe", // 机械战警：暴戾都市，实际游戏进程。
        "PBZ.exe", // 影之刃零。
        "ds.exe", // 死亡搁浅（含导演剪辑版）。
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
