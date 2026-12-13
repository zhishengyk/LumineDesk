using System.Collections.Concurrent;
using System.Threading.Channels;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;

namespace LumineDesk.Core.Agent;

/// <summary>单消费者助手。采样、检索、记忆均独立于动作和推理线程。</summary>
internal sealed class SupervisorWorker
{
    /// <summary>签名与截图共享相同的采样时刻。</summary>
    private sealed record Sample(byte[] Jpeg, int[] Signature, double Time);

    /// <summary>只允许消费一次，记录画面前提和后续验证目标。</summary>
    private sealed record Ticket(AdvisorHint Hint, Sample Frame, string Objective, string Expected);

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

    /// <summary>最近已经开始执行的动作，不转发输入事件或原始日志。</summary>
    private readonly ConcurrentQueue<string> _actions = new();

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
    internal SupervisorWorker(SupervisorContext context, SupervisorSettings settings)
    {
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
    internal SupervisorStatus Status => _status with { Delivered = Volatile.Read(ref _delivered) };

    /// <summary>异步取消，不在主线程运行 HTTP 的取消回调。</summary>
    internal void Stop()
    {
        _ = _stop.CancelAsync();
        _frames.Writer.TryComplete();
        _ = Completion.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }

    /// <summary>将按键和移动方向归纳成一批短描述。</summary>
    internal void RememberAction(IReadOnlyList<ActionSlice> batch)
    {
        var keys = string.Join("+", batch.SelectMany(slice => slice.Keys).Distinct().Take(6));
        var x = Math.Sign(batch.Sum(slice => (long)slice.Dx));
        var y = Math.Sign(batch.Sum(slice => (long)slice.Dy));
        _actions.Enqueue($"{keys}({x},{y})");
        while (_actions.Count > 12)
        {
            _actions.TryDequeue(out _);
        }
    }

    /// <summary>非阻塞发布帧，且仅在未过期、画面相近时领取建议。</summary>
    internal AdvisorHint? Offer(byte[] jpeg, int[] signature)
    {
        if (_stop.IsCancellationRequested)
        {
            return null;
        }

        var sample = new Sample(jpeg, signature, _context.Clock.Now);
        if (Interlocked.Exchange(ref _sampleRequested, 0) != 0)
        {
            _frames.Writer.TryWrite(sample);
        }
        var ticket = Interlocked.Exchange(ref _pending, null);
        if (ticket is null || sample.Time - ticket.Frame.Time > 12 ||
            signature.Length == 0 || signature.Length != ticket.Frame.Signature.Length)
        {
            return null;
        }

        var delta = 0L;
        for (var i = 0; i < signature.Length; i++)
        {
            delta += Math.Abs((long)signature[i] - ticket.Frame.Signature[i]);
        }

        if (delta > signature.Length * 255 * ActionContinuity.SceneChangeMotion || _stop.IsCancellationRequested)
        {
            return null;
        }

        Interlocked.Exchange(ref _inflight, ticket);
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
            try { history.AddRange(_context.Memory.Load(_scope).TakeLast(12)); }
            catch (Exception) { _status = _status with { MemoryError = true }; }

            var policy = new SupervisorPolicy();
            await foreach (var frame in _frames.Reader.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                if (_context.Clock.Now - frame.Time > 2)
                {
                    Volatile.Write(ref _sampleRequested, 1);
                    continue;
                }

                try
                {
                    await AnalyzeAsync(frame, history, policy, token);
                    failures = 0;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref _pending, null);
                    _status = _status with { Phase = "error" };
                    failures = Math.Min(failures + 1, 3);
                }

                await Task.Delay(_context.IntervalMs << failures, token);
                Volatile.Write(ref _sampleRequested, 1);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // 停止、失焦与切换配置属于正常退出。
        }
    }

    /// <summary>先验证上次尝试，再决定当前是否需要纠偏。检索资料留给下一张新图核对。</summary>
    private async Task AnalyzeAsync(Sample frame, List<ProgressNote> history, SupervisorPolicy policy, CancellationToken token)
    {
        var sent = Interlocked.Exchange(ref _sent, null);
        if (sent is not null)
        {
            history.Add(new(sent.Objective, "", "", sent.Hint.Text, sent.Expected, "pending", "attempt"));
        }

        var input = new AdvisorInput(_context.Game, _context.Goal, frame.Jpeg, _actions.ToArray(),
            history.TakeLast(12).ToArray(), policy.Sources);
        var result = await _context.Model.AssessAsync(_settings, input, token);
        token.ThrowIfCancellationRequested();
        if (_context.Clock.Now - frame.Time > 12)
        {
            _status = _status with { Phase = "stale" };
            return;
        }

        var decision = policy.Evaluate(result, input.Actions, _context.Clock.Now, _settings.SearchEnabled);
        Interlocked.Exchange(ref _pending, null);
        if (_context.CanAppend && decision.Suggest)
        {
            Interlocked.Exchange(ref _pending, new Ticket(new(result.Hint, _context.CanReplan), frame, result.Objective, result.Expected));
        }

        _status = new(decision.Phase, !_context.CanAppend, result.Objective, result.Evidence, result.Plan,
            decision.Suggest ? result.Hint : "", result.Outcome, decision.SearchStatus, decision.References,
            MemoryError: _status.MemoryError);
        Remember(history, result, decision.Phase);

        token.ThrowIfCancellationRequested();
        try { _context.Memory.Save(_scope, history.ToArray(), token); }
        catch (Exception) when (!token.IsCancellationRequested) { _status = _status with { MemoryError = true }; }

        if (decision.Query is { } query)
        {
            token.ThrowIfCancellationRequested();
            _status = _status with { Search = "searching" };
            try
            {
                var sources = await _context.Search.FindAsync(_settings, query, token);
                token.ThrowIfCancellationRequested();
                policy.SetSources(sources);
                _status = _status with { Search = sources.Length == 0 ? "empty" : "checking" };
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                _status = _status with { Search = "unavailable" };
            }
        }
    }

    /// <summary>同目标同状态只保留最近两次观察，优先保留完成证据与已尝试的纠偏。</summary>
    internal static void Remember(List<ProgressNote> history, Assessment result, string phase)
    {
        var attempt = history.FindLastIndex(note => note.State == "attempt" && note.Outcome == "pending");
        if (attempt >= 0 && result.Outcome is "success" or "failed")
        {
            history[attempt] = history[attempt] with { Outcome = result.Outcome, Evidence = result.Evidence };
        }

        var note = new ProgressNote(result.Objective, result.Evidence, result.Plan, "", "", result.Outcome, phase);
        if (history.Count >= 2 && history[^1].State == phase && history[^1].Objective == result.Objective &&
            history[^2].State == phase && history[^2].Objective == result.Objective)
        {
            history.RemoveAt(history.Count - 2);
        }

        history.Add(note);
        while (history.Count > 12)
        {
            var index = history.FindIndex(0, history.Count - 4, item => item.State is not ("attempt" or "complete"));
            history.RemoveAt(Math.Max(index, 0));
        }
    }
}
