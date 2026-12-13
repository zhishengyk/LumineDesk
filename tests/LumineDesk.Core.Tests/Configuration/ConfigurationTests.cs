using LumineDesk.Core.Configuration;

namespace LumineDesk.Core.Tests.Configuration;

/// <summary>配置解析与合并。</summary>
public class ConfigurationTests
{
    /// <summary>仅匹配实际客户端进程，两个语言配置都支持多个版本。</summary>
    [Theory]
    [InlineData("world_of_warcraft_cn")]
    [InlineData("world_of_warcraft_en")]
    public void Warcraft_IdentifiesGameWindowsOnly(string game)
    {
        var profile = new AppSettings().Games[game];
        Assert.True(profile.MatchesProcess("WOW.EXE"));
        Assert.True(profile.MatchesProcess("WowClassic.exe"));
        Assert.False(profile.MatchesProcess("World of Warcraft Launcher.exe"));
        Assert.False(profile.MatchesProcess("Battle.net.exe"));
        Assert.False(profile.MatchesProcess("Wow.exe.bak"));
        Assert.False(profile.MatchesProcess(""));
        Assert.False(new GameProfileSettings().MatchesProcess(""));
    }

    /// <summary>帧尺寸解析，宽高上限 1920x1080。</summary>
    [Theory]
    [InlineData(null, 1280, 720)]
    [InlineData("", 1280, 720)]
    [InlineData("1280x720", 1280, 720)]
    [InlineData(" 960X540 ", 960, 540)]
    [InlineData("auto", 1920, 1080)]
    [InlineData("3840x2160", 1920, 1080)]
    [InlineData("160x90", 160, 90)]
    public void FrameSize_Parse(string? spec, int width, int height)
    {
        Assert.Equal(new FrameSize(width, height), FrameSize.Parse(spec));
    }

    /// <summary>非法的帧尺寸。</summary>
    [Theory]
    [InlineData("1280")]
    [InlineData("159x90")]
    [InlineData("axb")]
    public void FrameSize_RejectsInvalid(string spec)
    {
        Assert.Throws<ArgumentException>(() => FrameSize.Parse(spec));
    }

    /// <summary>大于目标时等比缩小，小于目标时不放大。</summary>
    [Theory]
    [InlineData(1920, 1080, 1280, 720, 1280, 720)]
    [InlineData(1280, 720, 1280, 720, 1280, 720)]
    [InlineData(800, 600, 1280, 720, 800, 600)]
    [InlineData(2560, 1080, 1280, 720, 1280, 540)]
    [InlineData(1920, 1080, 864, 480, 853, 480)]
    [InlineData(4000, 10, 1280, 720, 1280, 32)]
    public void FrameSize_ComputeTarget(int width, int height, int maxWidth, int maxHeight, int expectedWidth, int expectedHeight)
    {
        Assert.Equal((expectedWidth, expectedHeight), new FrameSize(maxWidth, maxHeight).ComputeTarget(width, height));
    }

    /// <summary>界面指令优先，其次游戏配置，最后全局默认值；按键名规范化。</summary>
    [Fact]
    public void Resolve_AppliesPrecedence()
    {
        var settings = new AppSettings();
        var genshin = GameConfigResolver.Resolve(settings, "genshin_impact_cn");
        Assert.Equal("推进游戏主线剧情，逐步探索和解锁地图", genshin.Instruction);
        Assert.Equal("YuanShen.exe", genshin.ProcessName);
        Assert.Equal(new HashSet<string> { "w", "a", "s", "d" }, genshin.HandoffReleaseKeys);

        var unknown = GameConfigResolver.Resolve(settings, "my_game");
        Assert.Equal(settings.DefaultInstruction, unknown.Instruction);
        Assert.Null(unknown.ProcessName);

        var overridden = GameConfigResolver.Resolve(settings, "genshin_impact_cn", "去蒙德城");
        Assert.Equal("去蒙德城", overridden.Instruction);
    }

    /// <summary>非法按键名、鼠标键设为持续语义、重复按键都被拒绝。</summary>
    [Fact]
    public void Resolve_RejectsInvalidProfiles()
    {
        var settings = new AppSettings();
        settings.Games["x"] = new GameProfileSettings { HandoffReleaseKeys = ["W", "Foo"] };
        Assert.Throws<ArgumentException>(() => GameConfigResolver.Resolve(settings, "x"));

        settings.Games["x"] = new GameProfileSettings { ActionProfile = new() { ["LB"] = "continuous" } };
        Assert.Throws<ArgumentException>(() => GameConfigResolver.Resolve(settings, "x"));

        settings.Games["x"] = new GameProfileSettings { ActionProfile = new() { ["W"] = "continuous", ["w"] = "pulse" } };
        Assert.Throws<ArgumentException>(() => GameConfigResolver.Resolve(settings, "x"));

        settings.Games["x"] = new GameProfileSettings { ActionProfile = new() { ["W"] = "walk" } };
        Assert.Throws<ArgumentException>(() => GameConfigResolver.Resolve(settings, "x"));

        settings.Games["x"] = new GameProfileSettings { ActionProfile = new() { ["W"] = "continuous", ["Space"] = "pulse" } };
        var resolved = GameConfigResolver.Resolve(settings, "x");
        Assert.Equal(ActionKind.Continuous, resolved.ActionProfile["w"]);
        Assert.Equal(ActionKind.Pulse, resolved.ActionProfile["space"]);
    }

    /// <summary>最大延长时长限制在 0~250。</summary>
    [Fact]
    public void ContinuitySettings_ValidatesRange()
    {
        Assert.Throws<ArgumentException>(() => new ContinuitySettings { MaxExtensionMs = 251 }.Validate());
        Assert.Throws<ArgumentException>(() => new ContinuitySettings { MaxExtensionMs = -1 }.Validate());
        new ContinuitySettings { MaxExtensionMs = 250 }.Validate();
    }

    /// <summary>选择“不影响”时接管暂停时长为 0。</summary>
    [Fact]
    public void UserTakeover_EffectivePauseSeconds()
    {
        Assert.Equal(0.75, new UserTakeoverSettings().EffectivePauseSeconds);
        Assert.Equal(0, new UserTakeoverSettings { Mode = UserTakeoverMode.Ignore }.EffectivePauseSeconds);
    }
}
