using System.Globalization;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.App.Services;

/// <summary>一次性的分身启动请求。仅可附加公开参考文字，不能改写用户目标或服务配置。</summary>
internal sealed record ChildLaunchRequest(uint ProcessId, string Game, string? AdvisorReference = null,
    bool AllowReferenceUpdates = false)
{
    /// <summary>在与启动器约定的远程会话中解析目标。控制台或参数不完整时保持手动模式。</summary>
    internal static ChildLaunchRequest? Parse(string[] args, int sessionId, bool remote)
    {
        if (!remote || sessionId <= 0 || args is not ["--start-in-child", var session, var process, var game, ..] ||
            session != sessionId.ToString(CultureInfo.InvariantCulture) ||
            !uint.TryParse(process, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
            pid == 0 || string.IsNullOrWhiteSpace(game)) return null;
        if (args.Length == 4) return new(pid, game);
        if (args.Length != 6 || args[4] is not ("--advisor-reference-base64" or "--live-advisor-reference-base64")) return null;
        try
        {
            var bytes = Convert.FromBase64String(args[5]);
            var text = new System.Text.UTF8Encoding(false, true).GetString(bytes).Trim();
            return text.Length == 0 || text.Contains('\0') ? null
                : new(pid, game, text, args[4] == "--live-advisor-reference-base64");
        }
        catch (Exception ex) when (ex is FormatException or System.Text.DecoderFallbackException) { return null; }
    }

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
