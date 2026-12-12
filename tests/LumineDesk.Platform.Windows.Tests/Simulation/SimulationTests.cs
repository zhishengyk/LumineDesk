using LumineDesk.Core.Agent;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Platform.Windows.Imaging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LumineDesk.Platform.Windows.Tests.Simulation;

/// <summary>模拟游戏环境：不需要真实窗口，能产出可编码的 1920×1080 画面，视角随相对移动变化。</summary>
public class SimulationTests
{
    /// <summary>不选窗口也能创建环境；画面可编码，鼠标移动后画面签名改变；窗口始终在前台。</summary>
    [Fact]
    public void SimulatedEnvironment_ProducesFramesWithoutWindow()
    {
        var factory = new Win32GameEnvironmentFactory(SystemClock.Instance, NullLoggerFactory.Instance);
        using var environment = factory.Create(new GameEnvironmentRequest(0, CaptureMode.Wgc, 0, Simulated: true, JpegQuality: 72));

        Assert.Null(environment.Window.Validate());
        Assert.Equal(environment.Window.Handle, environment.Window.GetForegroundWindow());

        var first = WaitForFrame(environment.Frames, 0);
        int[] before;
        using (first)
        {
            Assert.Equal(1920, first.Width);
            Assert.Equal(1080, first.Height);
            var size = FrameSize.Parse("1280x720");
            var encoded = environment.Encoder.Encode(first, size);
            Assert.True(encoded.Jpeg.Length > 0);
            using var reference = new FrameEncoder(72);
            Assert.Equal(reference.Encode(first, size).Jpeg, encoded.Jpeg);
            before = environment.Encoder.ComputeSignature(first);
        }

        // 移动之后至少隔一帧再取，避免取到移动前已开始生成的那一帧。
        Assert.True(environment.Input.MoveRelative(500, 800));
        using var second = WaitForFrame(environment.Frames, environment.Frames.LatestFrameId + 2);
        Assert.NotEqual(before, environment.Encoder.ComputeSignature(second));
    }

    /// <summary>等待帧号不小于 <paramref name="minimumId"/> 的一帧。</summary>
    private static IFrameLease WaitForFrame(IFrameSource frames, long minimumId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            if (frames.LatestFrameId >= Math.Max(1, minimumId) && frames.TryAcquireLatest() is { } lease)
            {
                if (lease.FrameId >= minimumId)
                {
                    return lease;
                }

                lease.Dispose();
            }

            Thread.Sleep(5);
        }

        throw new TimeoutException("No simulated frame");
    }
}
