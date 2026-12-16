using LumineDesk.Core.Protocol;
using Microsoft.Extensions.Logging;

namespace LumineDesk.Core.Agent;

/// <summary>
/// 输入部分：按键状态、批次执行和松键（原版 <c>step</c> / <c>_execute_one_step</c> / <c>_release_keys</c>）。
/// </summary>
public sealed partial class GameController
{
    /// <summary>Ctrl 系列按键；按住任一 Ctrl 时屏蔽 F12，把 Ctrl+F12 留给操作者停止程序。</summary>
    private static readonly string[] CtrlKeys = ["ctrl", "ctrlleft", "ctrlright"];

    /// <summary>当前由模型按住的按键。</summary>
    private readonly HashSet<string> _activeKeys = new(StringComparer.Ordinal);

    /// <summary>被拦截的鼠标手势，直到切片明确松开为止，防止跨批拖移时补发按下。</summary>
    private readonly HashSet<string> _suppressedButtons = new(StringComparer.Ordinal);

    /// <summary>仅配置了点击区域的会话需要记录过滤前后的差异。</summary>
    internal bool HasClickGuard => _options.BlockedClickRegions.Count != 0;

    /// <summary>保护 <see cref="_activeKeys"/>。</summary>
    private readonly object _keysLock = new();

    /// <summary>是否正在实时执行批次（原版 <c>_executing_realtime</c>）。</summary>
    private volatile bool _executingRealtime;

    /// <summary>正在执行批次的线程，只有它使用高精度等待。</summary>
    private volatile int _realtimeThreadId;

    /// <summary>当前按住的按键快照。</summary>
    public IReadOnlySet<string> ActiveKeys
    {
        get
        {
            lock (_keysLock)
            {
                return new HashSet<string>(_activeKeys, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// 执行一批动作的全部切片，可选择在批次结束后保持输入（原版 <c>step</c>）。
    /// 这里不截图；交接回调在持有输入期间自行检查焦点；回调缺省或返回 false 时松开所有输入。
    /// </summary>
    /// <param name="action">动作切片。</param>
    /// <param name="keepInputs">批次结束后调用，返回 true 表示保留当前按住的键交给下一批。</param>
    /// <param name="onSlice">每个切片执行后调用。</param>
    /// <param name="onBatchComplete">最后一个切片之后、交接检查之前调用。</param>
    /// <param name="continueInput">可选的临时输入授权。每个切片前检查，撤销后立即松键，不进行交接。</param>
    public void Step(IReadOnlyList<ActionSlice> action, Func<bool>? keepInputs = null,
        Action<ActionSlice>? onSlice = null, Action? onBatchComplete = null, Func<bool>? continueInput = null)
    {
        var retainInputs = false;
        try
        {
            AssertGameFocus();
            _realtimeThreadId = Environment.CurrentManagedThreadId;
            _executingRealtime = true;
            foreach (var slice in action)
            {
                if (continueInput is not null && !continueInput()) return;
                ExecuteOneStep(slice);
                onSlice?.Invoke(_suppressedButtons.Count == 0 ? slice :
                    slice with { Keys = slice.Keys.Where(key => !_suppressedButtons.Contains(key)).ToArray() });
            }

            onBatchComplete?.Invoke();
            if (keepInputs is null)
            {
                CheckRealtimeInput();
            }
            else
            {
                retainInputs = keepInputs();
            }
        }
        finally
        {
            _executingRealtime = false;
            if (!retainInputs)
            {
                ExecuteNoOp();
            }
        }
    }

    /// <summary>检查停止；实时执行中还要检查焦点（原版 <c>_check_realtime_input</c>）。</summary>
    public void CheckRealtimeInput()
    {
        CheckStop();
        if (_executingRealtime)
        {
            AssertGameFocus();
        }
    }

    /// <summary>
    /// 松开指定按键，每个键最多重试 3 次（原版 <c>_release_keys</c>）。
    /// </summary>
    /// <exception cref="InvalidOperationException">有按键无法松开。</exception>
    public void ReleaseKeys(IEnumerable<string> keys)
    {
        var failures = new SortedDictionary<string, Exception>(StringComparer.Ordinal);
        foreach (var key in keys.ToList())
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    SetKey(key, false);
                }
                catch (Exception exception)
                {
                    failures[key] = exception;
                    continue;
                }

                RemoveActiveKey(key);
                failures.Remove(key);
                break;
            }
        }

        if (failures.Count > 0)
        {
            throw new InvalidOperationException($"Failed to release inputs: {string.Join(", ", failures.Keys)}",
                failures.Values.First());
        }
    }

    /// <summary>松开所有由模型按住的输入（原版 <c>_execute_no_op_action</c>）。</summary>
    public void ExecuteNoOp() => ReleaseKeys(ActiveKeys);

    /// <summary>
    /// 执行一个切片（原版 <c>_execute_one_step</c>）：松开不再需要的键，按下新键，移动鼠标和滚轮，
    /// 然后等到本切片的 deadline。每个切片有独立的时长，调度延迟不会压缩后续切片；失焦等待的时间会顺延。
    /// </summary>
    private void ExecuteOneStep(ActionSlice slice)
    {
        CheckRealtimeInput();
        if (Math.Abs(slice.Dx) > ActionProtocol.MaxMouseDelta || Math.Abs(slice.Dy) > ActionProtocol.MaxMouseDelta
            || Math.Abs(slice.Wheel) > ActionProtocol.MaxWheelDelta)
        {
            throw new ArgumentException("Action mouse values must be bounded integers: dx/dy <= 10000, wheel <= 120");
        }

        var started = _clock.Now;
        var focusWaitBefore = _focusWaitSeconds;

        var desired = new List<string>();
        foreach (var key in slice.Keys)
        {
            var name = KeyNames.MouseButtons.Contains(key) ? key : key.ToLowerInvariant();
            if (!desired.Contains(name))
            {
                desired.Add(name);
            }
        }

        // 把停止组合键留给操作者。
        if (desired.Any(key => CtrlKeys.Contains(key)))
        {
            desired.Remove("f12");
        }

        if (_suppressedButtons.Count != 0) _suppressedButtons.RemoveWhere(key => !desired.Contains(key));
        var active = ActiveKeys;
        ReleaseKeys(active.Where(key => !desired.Contains(key)));

        // 实时交接时，已经按住的键不重复发送按下事件；暂停后恢复的调用保留原版的重复按下行为。
        var pressKeys = _executingRealtime ? desired.Where(key => !active.Contains(key)).ToList() : desired;
        foreach (var key in pressKeys)
        {
            CheckRealtimeInput();
            PressKey(key);
        }

        CheckRealtimeInput();
        if (slice.Dx != 0 || slice.Dy != 0)
        {
            if (!_input.MoveRelative(slice.Dx, slice.Dy))
            {
                throw new InvalidOperationException("Input mouse movement failed");
            }
        }

        if (slice.Wheel != 0)
        {
            CheckRealtimeInput();
            if (!_input.Scroll(slice.Wheel))
            {
                throw new InvalidOperationException("Input mouse wheel failed");
            }
        }

        var deadline = started + _options.ActionDurationSeconds + (_focusWaitSeconds - focusWaitBefore);
        Wait(deadline - _clock.Now);

        // 只统计没有失焦等待的切片：它们的目标时长就是 33.3 ms。
        if (_focusWaitSeconds == focusWaitBefore)
        {
            _monitor.OnSliceExecuted(_clock.Now - started, _options.ActionDurationSeconds);
        }
    }

    /// <summary>首次按下及失焦恢复共用此入口。只过滤鼠标按下，已发送的按键始终允许松开。</summary>
    private void PressKey(string key)
    {
        if (HasClickGuard && KeyNames.MouseButtons.Contains(key))
        {
            if (_suppressedButtons.Contains(key)) return;
            var cursor = _window.CursorPosition();
            if (cursor is not { } p || _options.BlockedClickRegions.Any(region => region.Contains(p.X, p.Y)))
            {
                _suppressedButtons.Add(key);
                _logger.LogInformation("Blocked {Button} press at {Cursor}", key, cursor);
                return;
            }
        }
        AddActiveKey(key);
        SetKey(key, true);
    }

    /// <summary>按下或松开一个键，系统拒绝时抛出异常（原版 <c>_set_key</c>）。</summary>
    private void SetKey(string key, bool pressed)
    {
        if (!_input.SetKey(key, pressed))
        {
            throw new InvalidOperationException($"Input {(pressed ? "press" : "release")} failed for '{key}'");
        }
    }

    /// <summary>记录一个按住的键。</summary>
    private void AddActiveKey(string key)
    {
        lock (_keysLock)
        {
            _activeKeys.Add(key);
        }
    }

    /// <summary>移除一个按住的键。</summary>
    private void RemoveActiveKey(string key)
    {
        lock (_keysLock)
        {
            _activeKeys.Remove(key);
        }
    }
}
