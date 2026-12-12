using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.App.Tests;

/// <summary>界面测试的固定窗口目录，不依赖测试机器上实际打开的程序。</summary>
internal sealed class UiWindowCatalog : IWindowCatalog
{
    /// <summary>两个可用的已知游戏和一个尺寸不合适的窗口。</summary>
    private readonly GameWindowInfo[] _windows =
    [
        new(101, "原神", "YuanShen.exe", "UnityWndClass", 1280, 720, 144, false, null),
        new(102, "Cyberpunk 2077", "Cyberpunk2077.exe", "Cyberpunk", 1920, 1080, 96, false, null),
        new(103, "其他游戏", "OtherGame.exe", "OtherGame", 1280, 735, 96, false, "游戏画面尺寸不受支持"),
    ];

    /// <inheritdoc />
    public IReadOnlyList<GameWindowInfo> List() => _windows;

    /// <inheritdoc />
    public IReadOnlyList<GameWindowInfo> Find(WindowMatch match) => _windows.Where(window =>
        string.Equals(window.ProcessName, match.ProcessName, StringComparison.OrdinalIgnoreCase)).ToArray();

    /// <inheritdoc />
    public GameWindowInfo? Describe(nint handle) => _windows.FirstOrDefault(window => window.Handle == handle);
}
