using LumineDesk.Core.Agent;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Platform.Windows.Window;
using Microsoft.Extensions.Logging.Abstractions;

namespace LumineDesk.Platform.Windows.Tests.Window;

/// <summary>窗口相关。测试可能运行在没有桌面的会话中，只检查不依赖具体窗口的行为。</summary>
public class WindowTests
{
    /// <summary>只接受两种完整的物理像素尺寸，不接受混搭宽高或带额外边框的尺寸。</summary>
    [Theory]
    [InlineData(1280, 720, true)]
    [InlineData(1920, 1080, true)]
    [InlineData(1280, 1080, false)]
    [InlineData(1920, 720, false)]
    [InlineData(1284, 735, false)]
    [InlineData(0, 0, false)]
    public void ValidateSize_ChecksExactPairs(int width, int height, bool supported)
    {
        Assert.Equal(supported, WindowGeometry.ValidateSize((width, height), null) is null);
    }

    /// <summary>切换到另一种有效尺寸也应重新开始会话，防止旧帧产生的移动与画面错位。</summary>
    [Fact]
    public void ValidateSize_RejectsMidSessionChanges()
    {
        Assert.Null(WindowGeometry.ValidateSize((1280, 720), (1280, 720)));
        Assert.NotNull(WindowGeometry.ValidateSize((1280, 720), (1920, 1080)));
        Assert.NotNull(WindowGeometry.ValidateSize((1920, 1080), (1280, 720)));
    }

    /// <summary>未选择或已关闭的窗口给出明确的错误。</summary>
    [Fact]
    public void Validate_ReportsMissingWindows()
    {
        var factory = new Win32GameEnvironmentFactory(SystemClock.Instance, NullLoggerFactory.Instance);
        Assert.Equal("No game window selected", factory.ValidateWindow(0));
        Assert.Equal("The selected game window has closed", factory.ValidateWindow(0x7FFF_FFF0));
        Assert.Throws<InvalidOperationException>(() =>
            factory.Create(new GameEnvironmentRequest(0x7FFF_FFF0, CaptureMode.Wgc, 0.75)));
    }

    /// <summary>枚举窗口不报错，不包含本进程的窗口；不存在的句柄返回 null。</summary>
    [Fact]
    public void Catalog_ListsWindows()
    {
        var catalog = new WindowCatalog();
        var windows = catalog.List();
        Assert.All(windows, info =>
        {
            Assert.NotEqual(string.Empty, info.Title);
            Assert.True(info.Error is not null || GameWindowInfo.IsSupportedSize(info.ClientWidth, info.ClientHeight));
        });
        Assert.Null(catalog.Describe(0x7FFF_FFF0));
        Assert.Empty(catalog.Find(new WindowMatch { ProcessName = "no-such-process-" + Guid.NewGuid() + ".exe" }));
    }
}
