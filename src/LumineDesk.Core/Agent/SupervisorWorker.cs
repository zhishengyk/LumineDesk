using System.Threading.Channels;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.Core.Agent;

/// <summary>单消费者助手。采样、检索、记忆均独立于动作和推理线程。</summary>
internal sealed class SupervisorWorker
{
    /// <summary>签名与截图共享相同的采样时刻。</summary>
    private sealed record Sample(byte[] Jpeg, int[] Signature, double Time, int Id, double At);

    /// <summary>只允许消费一次，记录画面前提和后续验证目标。</summary>
    private sealed record Ticket(AdvisorHint Hint, Sample Frame, string Objective, string Expected, double? WaitSeconds = null)
    {
        /// <summary>由领取线程告知画面校验结果，空值表示通过。模型服务回执另行确认。</summary>
        internal TaskCompletionSource<string?> SceneCheck { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>会话依赖。</summary>
    private readonly SupervisorContext _context;

    /// <summary>本次工作者绑定的设置。</summary>
    private readonly SupervisorSettings _settings;

    /// <summary>按目标与服务隔离的本地记忆名称。</summary>
    private readonly string _scope;

    /// <summary>只保留最近的帧，不堆积视觉请求。</summary>
    private readonly Channel<Sample> _frames = Channel.CreateBounded<Sample>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest,
    });

    /// <summary>运行历史仅向本次观察开放只读视图。</summary>
    internal SessionHistory History { get; }

    /// <summary>由模型在上次观察时显式指定的预读请求。</summary>
    private HistoryRead[]? _prefetch;

    /// <summary>助手上次主动选中的参考图，工作者终止后自动释放。</summary>
    private GuideReference? _guideReference;

    /// <summary>只从同一任务的本地记忆恢复会话编号，检索词和模型不能指定其他会话。</summary>
    private readonly HashSet<Guid> _guideRuns = [];

    /// <summary>独立的停用令牌，随游戏停止一起取消。</summary>
    private readonly CancellationTokenSource _stop;

    /// <summary>给采集线程的单次建议。</summary>
    private Ticket? _pending;

    /// <summary>只在后台准备好时申请下一帧，避免每帧计算签名。</summary>
    private int _sampleRequested = 1;

    /// <summary>只有采样或领取建议时才需要访问像素。</summary>
    internal bool NeedsFrame => Volatile.Read(ref _sampleRequested) != 0 || Volatile.Read(ref _pending) is not null;

    /// <summary>等待本轮模型回执的建议。</summary>
    private Ticket? _inflight;

    /// <summary>已成功附带的建议，交给下次视觉判断验证。</summary>
    private Ticket? _sent;

    /// <summary>供界面读取的快照。</summary>
    private volatile SupervisorStatus _status;

    /// <summary>已确认收到建议的请求数。</summary>
    private int _delivered;

    /// <summary>启动后台消费者。</summary>
    internal SupervisorWorker(SupervisorContext context, SupervisorSettings settings, SessionHistory? history = null)
    {
        History = history ?? new SessionHistory();
        _context = context;
        _settings = settings;
        _status = new("watching", !context.CanAppend);
        _scope = string.Join('\0', context.Game, context.Goal, settings.BaseUrl, settings.Model);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(context.Stop);
        Completion = Task.Run(() => RunAsync(_stop.Token));
    }

    /// <summary>停止后可等待后台清理，用于无游戏回放。</summary>
    internal Task Completion { get; }

    /// <summary>返回最近完成的观察结果。</summary>
    internal SupervisorStatus Status => _status with
    {
        Delivered = Volatile.Read(ref _delivered), WaitRemainingSeconds = WaitRemainingSeconds,
    };

    /// <summary>仅在建议通过场景校验后写入。使用单调时间，不受系统时间校正影响。</summary>
    private double _waitUntil = double.NegativeInfinity;

    /// <summary>工作者取消或计时到期后，下一帧立即回到正常推理。</summary>
    internal double WaitRemainingSeconds => _stop.IsCancellationRequested ? 0 :
        Math.Max(0, Volatile.Read(ref _waitUntil) - _context.Clock.Now);

    /// <summary>异步取消，不在主线程运行 HTTP 的取消回调。</summary>
    internal void Stop()
    {
        _ = _stop.CancelAsync();
        _frames.Writer.TryComplete();
        _ = Completion.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }

    /// <summary>非阻塞发布帧，且仅在画面相近时领取建议。</summary>
    internal AdvisorHint? Offer(byte[] jpeg, int[] signature, int frameId = 0)
    {
        if (_stop.IsCancellationRequested)
        {
            return null;
        }

        var sample = new Sample(jpeg, signature, _context.Clock.Now, frameId, _context.Clock.UnixNow);
        if (Interlocked.Exchange(ref _sampleRequested, 0) != 0)
        {
            _frames.Writer.TryWrite(sample);
        }
        var ticket = Interlocked.Exchange(ref _pending, null);
        if (ticket is null) return null;
        if (signature.Length == 0 || signature.Length != ticket.Frame.Signature.Length)
        {
            ticket.SceneCheck.TrySetResult("画面签名不可用，建议未送达。");
            return null;
        }

        var delta = 0L;
        for (var i = 0; i < signature.Length; i++)
        {
            delta += Math.Abs((long)signature[i] - ticket.Frame.Signature[i]);
        }

        if (delta > signature.Length * 255 * ActionContinuity.SceneChangeMotion || _stop.IsCancellationRequested)
        {
            ticket.SceneCheck.TrySetResult("交接前画面已改变，建议未送达。");
            return null;
        }

        if (ticket.WaitSeconds is { } seconds)
        {
            Volatile.Write(ref _waitUntil, _context.Clock.Now + seconds);
            ticket.SceneCheck.TrySetResult(null);
            return null;
        }
        Volatile.Write(ref _waitUntil, double.NegativeInfinity);
        Interlocked.Exchange(ref _inflight, ticket);
        ticket.SceneCheck.TrySetResult(null);
        return ticket.Hint;
    }

    /// <summary>拒绝来自上一代工作者或不同请求的回执。</summary>
    internal void Acknowledge(AdvisorHint hint)
    {
        var ticket = Volatile.Read(ref _inflight);
        if (ticket is not null && ReferenceEquals(ticket.Hint, hint) && !_stop.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _inflight, null);
            Interlocked.Exchange(ref _sent, ticket);
            Interlocked.Increment(ref _delivered);
        }
    }

    /// <summary>后台处理最新帧，错误退避只影响助手。</summary>
    private async Task RunAsync(CancellationToken token)
    {
        var history = new List<ProgressNote>();
        var failures = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            try { history.AddRange(_context.Memory.Load(_scope)); }
            catch (Exception) { _status = _status with { MemoryError = true }; }
            if (_settings.SearchEnabled)
            {
                foreach (var run in history.Select(n => n.Run).Append(History.Run))
                    if (Guid.TryParseExact(run, "N", out var id)) _guideRuns.Add(id);
            }

            await foreach (var frame in _frames.Reader.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                var delay = TimeSpan.FromMilliseconds(_context.IntervalMs);
                try
                {
                    var next = await AnalyzeAsync(frame, history, token);
                    if (next is >= 0 && next.Value < TimeSpan.MaxValue.TotalSeconds)
                        delay = TimeSpan.FromSeconds(next.Value);
                    var remaining = WaitRemainingSeconds;
                    if (remaining > 0 && remaining < delay.TotalSeconds) delay = TimeSpan.FromSeconds(remaining);
                    failures = 0;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref _pending, null);
                    _status = _status with { Phase = "error" };
                    failures = Math.Min(failures + 1, 3);
                }

                if (failures > 0) delay = TimeSpan.FromMilliseconds(_context.IntervalMs << failures);
                // 长等待拆成可取消的计时段，以适配 Task.Delay 的平台计时器范围。
                while (delay > TimeSpan.FromMilliseconds(int.MaxValue))
                {
                    await Task.Delay(int.MaxValue, token);
                    delay -= TimeSpan.FromMilliseconds(int.MaxValue);
                }
                await Task.Delay(delay, token);
                Volatile.Write(ref _sampleRequested, 1);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // 停止、失焦与切换配置属于正常退出。
        }
    }

    /// <summary>将历史和采集接口交给模型；只交接显式提交的游戏建议。</summary>
    private async Task<double?> AnalyzeAsync(Sample frame, List<ProgressNote> history, CancellationToken token)
    {
        var sent = Interlocked.Exchange(ref _sent, null);
        if (sent is not null)
        {
            history.Add(new(sent.Objective, "", "", sent.Hint.Text, sent.Expected, "pending", "attempt",
                sent.Frame.At, sent.Frame.Id, History.Run, TurnId: sent.Hint.TurnId));
            Persist(history.Count, history[^1], token);
        }

        var snapshot = History.Snapshot(history, frame.Id);
        // 更新当前图时同步刷新历史和建议的参考签名，旧画面不再参与场景比较。
        async Task<AdvisorView> Refresh(CancellationToken cancel)
        {
            Volatile.Write(ref _sampleRequested, 1);
            frame = await _frames.Reader.ReadAsync(cancel).ConfigureAwait(false);
            snapshot = History.Snapshot(history, frame.Id);
            return new(frame.Jpeg, frame.Id, frame.At, snapshot);
        }

        var input = new AdvisorInput(_context.Game, _context.Goal, frame.Jpeg, snapshot,
            _prefetch, frame.Id, frame.At, _settings.SearchEnabled ? _context.Search : null, Refresh,
            _context.CanAppend, _context.CanReplan, History.Track(null, token), History.Prerequisite,
            History.Unread(snapshot),
            history.FindLast(n => n.Run == History.Run && n.State != "attempt"),
            history.FindLast(n => n.Run == History.Run && n.State == "attempt"), WaitRemainingSeconds, _guideReference, _guideRuns);
        var result = await _context.Model.AssessAsync(_settings, input, token);
        token.ThrowIfCancellationRequested();
        var trackedTask = History.Track(result.TaskUpdate, token, snapshot.Index.Decisions.Count);
        _prefetch = result.NextRead;
        _guideReference = result.State == "complete" || result.TaskUpdate is { Task: var task } && string.IsNullOrWhiteSpace(task)
            ? null : result.GuideReference;
        var phase = result.State is "progress" or "blocked" or "complete" ? result.State : "watching";
        Interlocked.Exchange(ref _pending, null);
        Ticket? ticket = null;
        var wait = _settings.AllowTimedWait && result.WaitSeconds is >= 0 and < double.PositiveInfinity
            ? result.WaitSeconds : null;
        if (_context.CanAppend && (wait is not null || !string.IsNullOrWhiteSpace(result.Hint)))
        {
            var hint = new AdvisorHint(result.Hint, _context.CanReplan && result.Replan, result.TurnId);
            ticket = new Ticket(hint, frame, result.Objective, result.Expected, wait);
            Interlocked.Exchange(ref _pending, ticket);
        }

        _status = new(phase, !_context.CanAppend, result.Objective, result.Evidence, result.Plan,
            result.Hint, result.Outcome, result.Sources is { Length: > 0 } ? "retrieved" : "", result.Sources,
            MemoryError: _status.MemoryError, ReadCount: _status.ReadCount + result.ReadCount,
            SearchCount: _status.SearchCount + result.SearchCount, Goal: _context.Goal, TrackedTask: trackedTask);
        token.ThrowIfCancellationRequested();
        var updated = Remember(history, result, phase, frame.At, frame.Id, History.Run);
        if (updated >= 0) Persist(updated + 1, history[updated], token);
        Persist(history.Count, history[^1], token);
        // 旧建议已经丢弃时，直接请助手核对新画面，避免把未送达的方案当作正在执行。
        if (ticket is not null && await ticket.SceneCheck.Task.WaitAsync(token).ConfigureAwait(false) is { } reason)
        {
            token.ThrowIfCancellationRequested();
            history.Add(new(result.Objective, reason, result.Hint, "", "", "unknown", "undelivered",
                _context.Clock.UnixNow, frame.Id, History.Run, TurnId: result.TurnId));
            Persist(history.Count, history[^1], token);
            _status = _status with { Hint = "", Evidence = reason };
            return 0;
        }
        return result.NextObservationSeconds;
    }

    /// <summary>以追加方式保存观察；存储故障不能阻断模型操作。</summary>
    private void Persist(int id, ProgressNote note, CancellationToken token)
    {
        try { _context.Memory.Append(_scope, id, note, token); }
        catch (Exception) when (!token.IsCancellationRequested) { _status = _status with { MemoryError = true }; }
    }

    /// <summary>保留每次观察，返回需要更新的尝试下标，给模型自主查阅原始时间顺序。</summary>
    internal static int Remember(List<ProgressNote> history, Assessment result, string phase,
        double at = 0, int? frame = null, string? run = null)
    {
        var updated = -1;
        if (result.Outcome is "success" or "failed")
        {
            var attempt = history.FindLastIndex(note => note.State == "attempt" && note.Run == run);
            if (attempt >= 0 && history[attempt].Outcome == "pending")
            {
                history[attempt] = history[attempt] with { Outcome = result.Outcome, Evidence = result.Evidence };
                updated = attempt;
            }
        }

        history.Add(new(result.Objective, result.Evidence, result.Plan, "", "", result.Outcome, phase, at, frame, run,
            result.TaskUpdate, result.TurnId, result.Citations));
        return updated;
    }
}
