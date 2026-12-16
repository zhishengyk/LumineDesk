using LumineDesk.Core.Telemetry;
using Microsoft.Extensions.Logging;
using LumineDesk.Core.Application;

namespace LumineDesk.Core.Agent;

/// <summary>
/// 焦点部分，与原版完全一致：取帧前自动聚焦；执行中失焦时松开输入、等待 10 秒，切回后重新按下之前按住的键，超时报错。
/// </summary>
public sealed partial class GameController
{
    /// <summary>累计的失焦等待时间（秒），切片的 deadline 会顺延这段时间。</summary>
    private double _focusWaitSeconds;

    /// <summary>
    /// 游戏不在前台时尝试切过去（原版 <c>refocus_game_window</c>）：自动聚焦等待 2 秒，失败后提示用户在 10 秒内手动切回。
    /// </summary>
    /// <returns>是否发生了焦点切换。</returns>
    /// <exception cref="InvalidOperationException">窗口已关闭或无法聚焦。</exception>
    public bool RefocusGameWindow()
    {
        CheckStop();
        EnsureWindow();
        if (_window.GetForegroundWindow() == _window.Handle)
        {
            return false;
        }

        _monitor.OnStatus(new AgentStatus(AgentState.Refocusing, "Focusing the game window"));
        _window.SetCursorClip(false);
        if (_window.IsMinimized())
        {
            _window.Restore();
        }

        // 激活其他线程的窗口是异步的，不能用立即检查的结果判断失败。
        _window.RequestForeground();
        if (WaitForGameFocus(_options.RefocusSeconds))
        {
            _window.SetCursorClip(true);
            _monitor.OnStatus(new AgentStatus(AgentState.Running));
            return true;
        }

        _logger.LogWarning("Could not focus the game automatically; switch to it within {Seconds}s with Alt+Tab or a click. (Ctrl+F12 stops)",
            FormatSeconds(_options.FocusWaitSeconds));
        _monitor.OnStatus(new AgentStatus(AgentState.FocusLost, "Switch to the game window",
            _clock.Now + _options.FocusWaitSeconds));
        if (WaitForGameFocus(_options.FocusWaitSeconds))
        {
            _window.SetCursorClip(true);
            _monitor.OnStatus(new AgentStatus(AgentState.Running));
            return true;
        }

        var foreground = _window.GetForegroundWindow();
        throw new SessionFailureException(SessionFailureKind.FocusTimeout,
            $"Unable to focus the game window: target HWND={_window.Handle}, title='{_window.Title}'; " +
            $"foreground HWND={foreground}. Switch to the game when prompted.");
    }

    /// <summary>
    /// 游戏失焦时松开输入，最多等待 10 秒切回，然后重新按下之前按住的键（原版 <c>_assert_game_focus</c>）。
    /// 失焦期间解除鼠标范围限制。
    /// </summary>
    /// <returns>是否发生过失焦。</returns>
    /// <exception cref="InvalidOperationException">窗口已关闭，或失焦超过 10 秒。</exception>
    public bool AssertGameFocus()
    {
        CheckStop();
        EnsureWindow();
        if (_window.GetForegroundWindow() == _window.Handle)
        {
            return false;
        }

        var heldKeys = ActiveKeys;
        var started = _clock.Now;
        _window.SetCursorClip(false);
        while (true)
        {
            ExecuteNoOp();
            _logger.LogWarning("Game lost focus; input paused. Switch back within {Seconds}s. (Ctrl+F12 stops)",
                FormatSeconds(_options.FocusWaitSeconds));
            _monitor.OnStatus(new AgentStatus(AgentState.FocusLost, "Game lost focus",
                _clock.Now + _options.FocusWaitSeconds));
            if (!WaitForGameFocus(_options.FocusWaitSeconds))
            {
                throw new SessionFailureException(SessionFailureKind.FocusTimeout,
                    $"Game focus was lost for {FormatSeconds(_options.FocusWaitSeconds)} seconds; aborting input");
            }

            // 调用方恢复之前，把切片中已经按下的键重新按下；每按一个都重新检查焦点，以防再次失焦。
            var lostAgain = false;
            foreach (var key in heldKeys)
            {
                CheckStop();
                if (_window.Validate() is not null || _window.GetForegroundWindow() != _window.Handle)
                {
                    lostAgain = true;
                    break;
                }

                PressKey(key);
            }

            if (!lostAgain)
            {
                break;
            }
        }

        _focusWaitSeconds += _clock.Now - started;
        _window.SetCursorClip(true);
        _logger.LogInformation("Game focus restored; resuming.");
        _monitor.OnStatus(new AgentStatus(AgentState.Running));
        return true;
    }

    /// <summary>
    /// 返回当前前台窗口：是游戏窗口时返回其句柄，否则返回 0，不等待也不恢复输入（原版 <c>continuity_focus</c>）。
    /// </summary>
    public nint ContinuityFocus()
    {
        var foreground = _window.GetForegroundWindow();
        return foreground != 0 && foreground == _window.Handle ? foreground : 0;
    }

    /// <summary>
    /// 等待游戏回到前台（原版 <c>_wait_for_game_focus</c>），每 50 ms 检查一次。
    /// </summary>
    /// <returns>是否在超时前回到前台。</returns>
    private bool WaitForGameFocus(double timeout)
    {
        var deadline = _clock.Now + timeout;
        while (true)
        {
            CheckStop();
            EnsureWindow();
            if (_window.GetForegroundWindow() == _window.Handle)
            {
                return true;
            }

            var remaining = deadline - _clock.Now;
            if (remaining <= 0)
            {
                return false;
            }

            Wait(Math.Min(0.05, remaining));
        }
    }
}
