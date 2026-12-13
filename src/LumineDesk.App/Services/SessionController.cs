using LumineDesk.App.Composition;
using LumineDesk.Core.Application;
using LumineDesk.Core.Telemetry;
using LumineDesk.Platform.Windows.Guard;
using Microsoft.Extensions.Logging;

namespace LumineDesk.App.Services;

/// <summary>
/// 界面与 <see cref="SessionService"/> 之间的薄层：生成配置快照、监听 Ctrl+F12、会话结束后输出耗时汇总。
/// </summary>
public sealed class SessionController : IDisposable
{
    /// <summary>会话服务。</summary>
    private readonly SessionService _service;

    /// <summary>设置。</summary>
    private readonly SettingsService _settings;

    /// <summary>遥测汇总。</summary>
    private readonly TelemetryHub _hub;

    /// <summary>程序路径。</summary>
    private readonly AppPaths _paths;

    /// <summary>日志。</summary>
    private readonly ILogger<SessionController> _logger;

    /// <summary>停止热键（在程序整个生命周期内有效，与原版相同）。</summary>
    private readonly StopHotkey _hotkey;

    /// <summary>当前会话的完成任务。</summary>
    private Task<SessionOutcome>? _running;

    /// <summary>创建控制器并开始监听 Ctrl+F12。</summary>
    public SessionController(SessionService service, SettingsService settings, TelemetryHub hub, AppPaths paths,
        ILogger<SessionController> logger)
    {
        _service = service;
        _settings = settings;
        _hub = hub;
        _paths = paths;
        _logger = logger;
        _hotkey = new StopHotkey(OnStopHotkey);
    }

    /// <summary>正在运行的会话绑定的游戏窗口，没有会话时为 0。只在界面线程上读写。</summary>
    public nint ActiveWindow { get; private set; }

    /// <summary>主窗口第 2 步选中的游戏窗口，没有选中时为 0。只在界面线程上读写。</summary>
    public nint SelectedWindow { get; set; }

    /// <summary>
    /// 遮罩跟随的窗口：有会话时为会话绑定的窗口，否则为主窗口第 2 步选中的窗口。
    /// 这样会话没有启动或启动失败（例如连不上模型服务）时，遮罩也能在游戏上显示状态和错误。
    /// </summary>
    public nint OverlayTarget => ActiveWindow != 0 ? ActiveWindow : SelectedWindow;

    /// <summary>是否有会话在运行。</summary>
    public bool IsRunning => _service.IsRunning;

    /// <summary>最近一次会话的结果；会话进行中为 null。只在界面线程上读写（遮罩据此显示错误说明）。</summary>
    public SessionOutcome? LastOutcome { get; private set; }

    /// <summary>
    /// 运行一次会话，直到结束。必须在界面线程调用（读取设置）。
    /// </summary>
    /// <param name="game">游戏配置名。</param>
    /// <param name="instruction">任务指令，为 null 时使用游戏配置中的指令。</param>
    /// <param name="window">游戏窗口。</param>
    /// <param name="advisorReference">仅供本次会话助手按需参考的公开资料。</param>
    /// <param name="allowReferenceUpdates">仅本次明确启用的分身启动可更新公开资料。</param>
    public async Task<SessionOutcome> RunAsync(string game, string? instruction, nint window,
        string? advisorReference = null, bool allowReferenceUpdates = false)
    {
        LastOutcome = null;
        var snapshot = _settings.Snapshot();
        snapshot.ExecutionDataDirectory = _paths.Resolve(snapshot.ExecutionDataDirectory);
        _running = _service.StartAsync(new SessionRequest(snapshot, game, instruction, window, advisorReference,
            allowReferenceUpdates));
        ActiveWindow = window;
        SessionOutcome outcome;
        try
        {
            outcome = await _running;
        }
        finally
        {
            ActiveWindow = 0;
        }

        LastOutcome = outcome;
        _logger.LogInformation("Session {End}. {Summary}", outcome.End, _hub.FormatSummary());
        return outcome;
    }

    /// <summary>请求停止当前会话（不等待）。</summary>
    public void Stop() => _service.Stop();

    /// <summary>停止并等待会话收尾（退出程序时调用）。</summary>
    /// <param name="timeout">最长等待时间。</param>
    public void StopAndWait(TimeSpan timeout)
    {
        _service.Stop();
        if (_running is { IsCompleted: false } running && !running.Wait(timeout))
        {
            _logger.LogWarning("Session did not finish within {Timeout}", timeout);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _hotkey.Dispose();

    /// <summary>Ctrl+F12（在热键轮询线程上调用）。</summary>
    private void OnStopHotkey()
    {
        if (_service.IsRunning)
        {
            _logger.LogInformation("Ctrl+F12 pressed, stopping");
            _service.Stop();
        }
    }
}
