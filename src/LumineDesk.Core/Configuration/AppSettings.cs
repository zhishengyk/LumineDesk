namespace LumineDesk.Core.Configuration;

/// <summary>
/// 程序的全部持久化设置。默认值来自原版 <c>config.json</c> 与命令行参数的默认值。
/// </summary>
public sealed class AppSettings
{
    /// <summary>模型服务连接设置。</summary>
    public ModelServerSettings ModelServer { get; set; } = new();

    /// <summary>可选的通用任务助手，默认关闭。</summary>
    public SupervisorSettings Supervisor { get; set; } = new();

    /// <summary>截图设置。</summary>
    public CaptureSettings Capture { get; set; } = new();

    /// <summary>人手接管设置。</summary>
    public UserTakeoverSettings UserTakeover { get; set; } = new();

    /// <summary>动作交接设置（原版 <c>action_continuity</c>）。</summary>
    public ContinuitySettings ActionContinuity { get; set; } = new();

    /// <summary>遮罩窗口。</summary>
    public OverlaySettings Overlay { get; set; } = new();

    /// <summary>调试选项（模拟模型服务与游戏环境）。</summary>
    public DebugSettings Debug { get; set; } = new();

    /// <summary>默认任务指令（原版 <c>default_instruction</c>）。</summary>
    public string DefaultInstruction { get; set; } = "推进游戏主线剧情";

    /// <summary>默认的交接松开按键（原版 <c>default_handoff_release_keys</c>）。</summary>
    public List<string> DefaultHandoffReleaseKeys { get; set; } = ["W", "A", "S", "D"];

    /// <summary>各游戏的配置，键为提示词名（prompts/games 下的文件名）。</summary>
    public Dictionary<string, GameProfileSettings> Games { get; set; } = CreateDefaultGames();

    /// <summary>最大请求步数，0 表示一直运行到手动停止。</summary>
    public int MaxSteps { get; set; }

    /// <summary>执行日志目录。</summary>
    public string ExecutionDataDirectory { get; set; } = "execution_data";

    /// <summary>保留执行记录的运行次数，0 关闭次数限制。</summary>
    public int ExecutionDataMaxRuns { get; set; } = 30;

    /// <summary>所有本地执行日志的总容量上限（MiB），0 关闭容量限制和分段。</summary>
    public int ExecutionDataMaxMb { get; set; } = 2048;

    /// <summary>上次选择的游戏（提示词名）。</summary>
    public string? SelectedGame { get; set; }

    /// <summary>上次选择的窗口。</summary>
    public WindowMatch? LastWindow { get; set; }

    /// <summary>界面语言代码（如 zh-CN、en-US），为 null 时跟随系统。</summary>
    public string? Language { get; set; }

    /// <summary>随内置游戏提示词提供的默认配置。</summary>
    public static Dictionary<string, GameProfileSettings> CreateDefaultGames()
    {
        static GameProfileSettings Game(string instruction, string processName, List<string>? aliases = null) => new()
        {
            Instruction = instruction,
            ProcessName = processName,
            ProcessAliases = aliases,
            HandoffReleaseKeys = ["W", "A", "S", "D"],
        };

        return new Dictionary<string, GameProfileSettings>(StringComparer.Ordinal)
        {
            ["genshin_impact_cn"] = Game("推进游戏主线剧情，逐步探索和解锁地图", "YuanShen.exe"),
            ["genshin_impact_en"] = Game("Progress through the main storyline, exploring and unlocking the map", "GenshinImpact.exe"),
            ["cyberpunk_2077_cn"] = Game("推进游戏主线剧情", "Cyberpunk2077.exe"),
            ["cyberpunk_2077_en"] = Game("Progress through the main storyline", "Cyberpunk2077.exe"),
            ["spider_man_2_cn"] = Game("推进游戏主线剧情", "Spider-Man2.exe"),
            ["spider_man_2_en"] = Game("Progress through the main storyline", "Spider-Man2.exe"),
            ["world_of_warcraft_cn"] = Game("推进当前追踪的任务，完成目标后交付任务。", "Wow.exe", ["WowClassic.exe"]),
            ["world_of_warcraft_en"] = Game("Progress the tracked quest and turn it in once its objectives are complete.", "Wow.exe", ["WowClassic.exe"]),
        };
    }
}
