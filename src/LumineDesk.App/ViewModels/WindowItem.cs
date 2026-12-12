using System.Windows.Media;
using LumineDesk.App.Localization;
using LumineDesk.Core.Ports;

namespace LumineDesk.App.ViewModels;

/// <summary>
/// 主窗口第 2 步窗口列表中的一项。文字在创建时按当前语言生成，切换语言后重新创建。
/// 不可用的窗口给出一行修复建议，而不是显示原始检查信息。
/// </summary>
public sealed class WindowItem
{
    /// <summary>首字母图标的底色，按进程名稳定地选取。</summary>
    private static readonly Brush[] AvatarBrushes = CreateAvatarBrushes(
        "#5B8DEF", "#9B6BDF", "#E0663A", "#2FA37C", "#D9A21B", "#D2508B", "#3C9FC9", "#7A8A99");

    /// <summary>创建一项。</summary>
    /// <param name="info">窗口信息。</param>
    /// <param name="translator">翻译。</param>
    /// <param name="isKnownGame">进程名是否匹配某个游戏配置。</param>
    /// <param name="simulateGame">是否处于模拟游戏环境（此时不检查尺寸）。</param>
    public WindowItem(GameWindowInfo info, Translator translator, bool isKnownGame, bool simulateGame)
    {
        Info = info;
        IsKnownGame = isKnownGame;
        IsUsable = simulateGame || info.Error is null;
        var name = string.IsNullOrEmpty(info.Title) ? info.ProcessName : info.Title;
        Avatar = name.Length == 0 ? "?" : char.ToUpperInvariant(name.TrimStart()[0]).ToString();
        AvatarBrush = AvatarBrushes[(int)((uint)StableHash(info.ProcessName) % AvatarBrushes.Length)];
        var size = $"{info.ClientWidth}×{info.ClientHeight}";
        var scale = info.Dpi * 100 / 96;
        if (simulateGame)
        {
            CheckText = translator.Get("window.check.simulated");
            Hint = info.ProcessName;
        }
        else if (info.Error is null)
        {
            CheckText = "✓ " + size;
            Hint = info.DpiUnaware ? translator.Get("window.hint.dpiUnaware") : info.ProcessName;
            IsCaution = info.DpiUnaware;
        }
        else if (info.ClientWidth == 0 || info.ClientHeight == 0)
        {
            CheckText = "⚠ " + translator.Get("window.check.minimized");
            Hint = translator.Get("window.hint.minimized");
            IsCaution = true;
        }
        else if (!GameWindowInfo.IsSupportedSize(info.ClientWidth, info.ClientHeight))
        {
            CheckText = "⚠ " + size;
            Hint = scale == 100
                ? translator.Get("window.hint.size")
                : translator.Format("window.hint.sizeScaled", scale);
            IsCaution = true;
        }
        else
        {
            CheckText = "⚠ " + translator.Get("window.check.unavailable");
            Hint = info.Error;
            IsCaution = true;
        }
    }

    /// <summary>模拟游戏环境下“不选窗口”的占位项。</summary>
    /// <param name="translator">翻译。</param>
    public static WindowItem Simulated(Translator translator) =>
        new(new GameWindowInfo(0, translator.Get("window.simulated.title"), string.Empty, string.Empty, 1920, 1080, 96, false, null),
            translator, isKnownGame: true, simulateGame: true)
        {
            IsSimulated = true,
        };

    /// <summary>窗口信息。</summary>
    public GameWindowInfo Info { get; }

    /// <summary>窗口句柄；模拟占位项为 0。</summary>
    public nint Handle => Info.Handle;

    /// <summary>窗口标题，没有标题时为进程名。</summary>
    public string Title => string.IsNullOrEmpty(Info.Title) ? Info.ProcessName : Info.Title;

    /// <summary>首字母图标。</summary>
    public string Avatar { get; }

    /// <summary>首字母图标的底色。</summary>
    public Brush AvatarBrush { get; }

    /// <summary>右侧的检查结果：“✓ 1920×1080” 或 “⚠ 2560×1440”。</summary>
    public string CheckText { get; }

    /// <summary>标题下方的一行：可用时为进程名，不可用时为修复建议。</summary>
    public string Hint { get; }

    /// <summary>检查结果是否需要提醒（不可用，或不感知 DPI）。</summary>
    public bool IsCaution { get; }

    /// <summary>是否可以开始运行。</summary>
    public bool IsUsable { get; }

    /// <summary>进程名是否匹配某个游戏配置（排在列表前面）。</summary>
    public bool IsKnownGame { get; }

    /// <summary>是否为模拟游戏环境的占位项。</summary>
    public bool IsSimulated { get; private init; }

    /// <summary>与上一次枚举结果相比是否没有变化（用于定时刷新时避免重建列表）。</summary>
    public bool SameAs(WindowItem other) =>
        Handle == other.Handle && Info == other.Info && IsKnownGame == other.IsKnownGame && IsUsable == other.IsUsable
        && IsSimulated == other.IsSimulated;

    /// <summary>与进程无关的稳定哈希（string.GetHashCode 每次运行不同）。</summary>
    private static int StableHash(string text)
    {
        var hash = 17;
        foreach (var c in text.ToLowerInvariant())
        {
            hash = unchecked(hash * 31 + c);
        }

        return hash;
    }

    /// <summary>创建冻结的画刷。</summary>
    private static Brush[] CreateAvatarBrushes(params string[] colors) => colors.Select(color =>
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return (Brush)brush;
    }).ToArray();
}
