using LumineDesk.App.Services;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.App.Tests;

/// <summary>只测自动入口的授权范围，不打开真实游戏窗口。</summary>
public sealed class ChildLaunchTests
{
    /// <summary>本地控制台、其他会话、缺少进程或其他参数均不得自动运行。</summary>
    [Fact]
    public void RequiresExactRemoteSessionAndPositiveId()
    {
        string[] args = ["--start-in-child", "3", "27", "game"];
        Assert.Equal(new ChildLaunchRequest(27, "game"), ChildLaunchRequest.Parse(args, 3, true));
        Assert.Null(ChildLaunchRequest.Parse(args, 3, false));
        Assert.Null(ChildLaunchRequest.Parse(args, 4, true));
        Assert.Null(ChildLaunchRequest.Parse([], 3, true));
        Assert.Null(ChildLaunchRequest.Parse([.. args, "extra"], 3, true));
        Assert.Null(ChildLaunchRequest.Parse(["--start-in-child", "3", "0", "game"], 3, true));
    }

    /// <summary>公开资料只随校验通过的分身请求传递，错误编码不执行，不影响普通启动。</summary>
    [Fact]
    public void ReferenceIsScopedToOneVerifiedLaunch()
    {
        string[] basic = ["--start-in-child", "3", "27", "game"];
        const string text = "来自攻略的公开参考";
        string[] extra = [.. basic, "--advisor-reference-base64", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text))];
        Assert.Equal(text, ChildLaunchRequest.Parse(extra, 3, true)!.AdvisorReference);
        Assert.False(ChildLaunchRequest.Parse(extra, 3, true)!.AllowReferenceUpdates);
        Assert.False(ChildLaunchRequest.Parse(basic, 3, true)!.AllowReferenceUpdates);
        string[] live = [.. basic, "--live-advisor-reference-base64", extra[^1]];
        Assert.True(ChildLaunchRequest.Parse(live, 3, true)!.AllowReferenceUpdates);
        Assert.Null(ChildLaunchRequest.Parse(live, 3, false));
        Assert.Null(ChildLaunchRequest.Parse(live, 4, true));
        Assert.Null(ChildLaunchRequest.Parse([.. basic, "--live-advisor-reference-base64", ""], 3, true));
        Assert.Null(ChildLaunchRequest.Parse(extra, 4, true));
        Assert.Null(ChildLaunchRequest.Parse(extra, 3, false));
        Assert.Null(ChildLaunchRequest.Parse([.. basic, "--advisor-reference-base64", "!"], 3, true));
        Assert.Null(ChildLaunchRequest.Parse([.. basic, "--advisor-reference-base64", "/w=="], 3, true));
        Assert.Null(ChildLaunchRequest.Parse(basic, 3, true)!.AdvisorReference);
    }

    /// <summary>相同标题、进程重启、窗口复用、错误尺寸或多个候选都不允许错选。</summary>
    [Fact]
    public void MatchRequiresUniqueUsableProcessWindow()
    {
        var target = new ChildLaunchRequest(27, "game");
        var game = new GameProfileSettings { ProcessName = "game.exe" };
        var good = new GameWindowInfo(31, "Game", "Game.exe", "Game", 1920, 1080, 96, false, null) { ProcessId = 27 };
        var other = good with { Handle = 32, ProcessId = 28 };
        Assert.Equal((nint)31, target.Match([other, good], game));
        Assert.Equal((nint)0, target.Match([other], game));
        Assert.Equal((nint)0, target.Match([good, good with { Handle = 33 }], game));
        Assert.Equal((nint)0, target.Match([good with { ProcessName = "game-launcher.exe" }], game));
        Assert.Equal((nint)0, target.Match([good with { ProcessId = 99 }], game));
        Assert.Equal((nint)0, target.Match([good with { Error = "closed" }], game));
        Assert.Equal((nint)0, target.Match([good with { ClientWidth = 1366 }], game));
    }
}
