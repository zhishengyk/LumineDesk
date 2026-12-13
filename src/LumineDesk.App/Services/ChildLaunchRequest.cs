using System.Globalization;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.App.Services;

/// <summary>一次性的分身启动请求，只接受进程号和现有配置，不接受指令、密钥或服务地址。</summary>
internal sealed record ChildLaunchRequest(uint ProcessId, string Game)
{
    /// <summary>在与启动器约定的远程会话中解析目标。控制台或参数不完整时保持手动模式。</summary>
    internal static ChildLaunchRequest? Parse(string[] args, int sessionId, bool remote) =>
        remote && sessionId > 0 && args is ["--start-in-child", var session, var process, var game] &&
        session == sessionId.ToString(CultureInfo.InvariantCulture) &&
        uint.TryParse(process, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid != 0 &&
        !string.IsNullOrWhiteSpace(game) ? new(pid, game) : null;

    /// <summary>仅在同一个进程的唯一可用窗口与现有游戏配置吻合时返回句柄。</summary>
    internal nint Match(IEnumerable<GameWindowInfo> windows, GameProfileSettings profile)
    {
        nint found = 0;
        foreach (var info in windows)
        {
            if (info.ProcessId != ProcessId || info.Handle == 0 || info.Error is not null ||
                !GameWindowInfo.IsSupportedSize(info.ClientWidth, info.ClientHeight) ||
                !profile.MatchesProcess(info.ProcessName)) continue;
            if (found != 0) return 0;
            found = info.Handle;
        }
        return found;
    }
}
