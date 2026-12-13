using LumineDesk.Core.Configuration;

namespace LumineDesk.Core.Application;

/// <summary>
/// 启动一次运行的参数。
/// </summary>
/// <param name="Settings">设置快照，运行期间不再读取界面上的修改。</param>
/// <param name="Game">游戏（提示词名）。</param>
/// <param name="Instruction">界面填写的指令，为空时使用配置。</param>
/// <param name="WindowHandle">选中的游戏窗口。</param>
/// <param name="AdvisorReference">随运行结束释放的助手资料，独立于游戏任务。</param>
/// <param name="AllowReferenceUpdates">本次运行是否接受按会话编号发布的公开资料。</param>
public sealed record SessionRequest(AppSettings Settings, string Game, string? Instruction, nint WindowHandle,
    string? AdvisorReference = null, bool AllowReferenceUpdates = false);
