using LumineDesk.Core.Ports;
using LumineDesk.Platform.Windows.Capture;
using LumineDesk.Platform.Windows.Guard;
using LumineDesk.Platform.Windows.Imaging;
using LumineDesk.Platform.Windows.Simulation;
using LumineDesk.Platform.Windows.Timing;
using LumineDesk.Platform.Windows.Window;
using Microsoft.Extensions.Logging;

namespace LumineDesk.Platform.Windows;

/// <summary>
/// 为选中的窗口创建 Windows 环境；请求模拟环境时创建 <see cref="SimulatedGameEnvironment"/>。
/// </summary>
public sealed class Win32GameEnvironmentFactory : IGameEnvironmentFactory
{
    /// <summary>时钟。</summary>
    private readonly IClock _clock;

    /// <summary>日志工厂。</summary>
    private readonly ILoggerFactory _loggerFactory;

    /// <summary>日志。</summary>
    private readonly ILogger _logger;

    /// <summary>创建工厂。</summary>
    public Win32GameEnvironmentFactory(IClock clock, ILoggerFactory loggerFactory)
    {
        _clock = clock;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<Win32GameEnvironmentFactory>();
    }

    /// <inheritdoc />
    public string? ValidateWindow(nint windowHandle)
    {
        if (windowHandle == 0)
        {
            return "No game window selected";
        }

        return new Win32GameWindow(windowHandle).Validate();
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">窗口不可用。</exception>
    public IGameEnvironment Create(GameEnvironmentRequest request)
    {
        if (request.Simulated)
        {
            return CreateSimulated(request);
        }

        var window = new Win32GameWindow(request.WindowHandle);
        if (window.Validate() is { } error)
        {
            throw new InvalidOperationException(error);
        }

        if (WindowGeometry.IsDpiUnaware(request.WindowHandle))
        {
            _logger.LogWarning("The game window is not DPI aware and is stretched by Windows; relative mouse movement may be inaccurate.");
        }

        var disposables = new Stack<IDisposable>();
        try
        {
            var frames = CaptureSourceFactory.Create(request.CaptureMode, request.WindowHandle, _clock, _loggerFactory);
            disposables.Push(frames);
            var encoder = new FrameEncoder(request.JpegQuality);
            disposables.Push(encoder);
            var waiter = new HighResolutionWaiter(_loggerFactory.CreateLogger<HighResolutionWaiter>());
            disposables.Push(waiter);
            var takeover = new UserMouseGuard(request.TakeoverPauseSeconds, _loggerFactory.CreateLogger<UserMouseGuard>());
            return new Win32GameEnvironment(window, frames, encoder, waiter, takeover);
        }
        catch
        {
            while (disposables.TryPop(out var disposable))
            {
                disposable.Dispose();
            }

            throw;
        }
    }

    /// <summary>创建模拟环境：不校验窗口，不截图，不发送输入。</summary>
    private SimulatedGameEnvironment CreateSimulated(GameEnvironmentRequest request)
    {
        _logger.LogWarning("Using the simulated game environment: frames are generated and input is not sent.");
        var disposables = new Stack<IDisposable>();
        try
        {
            var camera = new SimulatedCamera();
            var frames = new SimulatedCaptureSource(camera, _clock, _loggerFactory.CreateLogger<SimulatedCaptureSource>());
            disposables.Push(frames);
            var encoder = new FrameEncoder(request.JpegQuality);
            disposables.Push(encoder);
            var waiter = new HighResolutionWaiter(_loggerFactory.CreateLogger<HighResolutionWaiter>());
            disposables.Push(waiter);
            var takeover = new UserMouseGuard(request.TakeoverPauseSeconds, _loggerFactory.CreateLogger<UserMouseGuard>());
            return new SimulatedGameEnvironment(new SimulatedGameWindow(request.WindowHandle), new SimulatedInput(camera),
                frames, encoder, waiter, takeover);
        }
        catch
        {
            while (disposables.TryPop(out var disposable))
            {
                disposable.Dispose();
            }

            throw;
        }
    }
}
