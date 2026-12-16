using System.Text.Json.Nodes;
using System.Threading.Channels;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;

namespace LumineDesk.Core.Agent;

/// <summary>单消费者助手。采样、检索、记忆均独立于动作和推理线程。</summary>
internal sealed partial class SupervisorWorker
{
    /// <summary>签名与截图共享相同的采样时刻。</summary>
    private sealed record Sample(byte[] Jpeg, int[] Signature, double Time, int Id, double At, int[] Colors);

    /// <summary>只允许消费一次，记录画面前提和后续验证目标。</summary>
    private sealed record Ticket(AdvisorHint Hint, Sample Frame, double? WaitSeconds, double? ReviewAfter,
        double? ReviewHold, InputReviewRequest? Review, bool ReleaseControl = false)
    {
        /// <summary>观察者在后台等回执。返回实际交接的帧或未交接原因，不占用推理线程。</summary>
        internal TaskCompletionSource<(Sample Frame, string? Error, bool Requested)> Receipt { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>显式要求的等待区间。只有复查等待随下一轮观察结束而提前释放。</summary>
    private sealed record WaitWindow(double Start, double End, bool ForReview = false, bool ForStep = false,
        TaskCompletionSource<double>? Released = null, AdvisorControl? Control = null);

    /// <summary>每次诊断或临时接管的输入暂停上限。继续占用需要助手主动续期。</summary>
    private const double InspectionSeconds = 5 * 60;

    /// <summary>只对交接后的实际批次启动等待。单纯观察还可按最近的取图帧核对助手答复期间的动作。</summary>
    private sealed record InputWatch(InputReviewRequest Request, int FirstFrame, int? DuringReviewActionId = null)
    {
        /// <summary>单调时间用于暂停计时，批次完成时间仅用于核对截图先后。</summary>
        internal TaskCompletionSource<(int Id, double At, double? CompletedAtUnix)> Hit { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>只在两轮之间接收命中通知，随当前工作者销毁。</summary>
    private volatile InputWatch? _watch;

    /// <summary>仅交给下一轮助手的动作编号，超时则只有请求的键名。</summary>
    private InputReviewResult? _inputReview;

    /// <summary>复用模型动作的实际执行日志，不接触系统键盘或鼠标。</summary>
    internal void Commit(JsonObject record)
    {
        CompleteStep(record);
        var watch = _watch;
        if (History.Commit(record, watch?.Request.Key) is { } id && watch is not null && id >= watch.FirstFrame)
            watch.Hit.TrySetResult((id, _context.Clock.Now, record.GetDouble("action_completed_at_unix")));
        // 只认本次暂停开始后生成并实际执行的空批次。此前排队的动作和仅已提交的等待都不算松键。
        if (_inspection is { Released: { Task.IsCompleted: false } released } window &&
            record.GetString("inference_status") == "advisor_wait" && record.GetString("action_status") == "executed" &&
            record["action_retained_keys"] is JsonArray { Count: 0 } &&
            record.GetDouble("inference_finished_monotonic") >= window.Start &&
            record.GetDouble("action_completed_at_unix") is { } completed)
            released.TrySetResult(completed);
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

    /// <summary>本步真实的检索收据，只在该工作者内提供。</summary>
    private GuideLookup? _lastStepSearch;

    /// <summary>仅当前工作者记住上次联查的候选，用于区分不同任务中相同的步骤文字。</summary>
    private SiteMatch? _previousSiteMatch;

    /// <summary>同目标上一次追踪的候选，只用于核对，不能恢复任务状态或旧攻略。</summary>
    private PriorStep? _unverifiedStep;

    /// <summary>模型为当前步骤留下的现场记录。仅在观察线程读写，不作为建议或持久化历史。</summary>
    private string? _stepMemory;

    /// <summary>仅由观察模型明确写入的跨步骤记录。与工作者同寿命，不写入 ProgressNote。</summary>
    private string? _sessionMemory;

    /// <summary>只接受当前工作者成功结束的观察所提交的笔记，新运行不继承旧的路线或图片。</summary>
    private WorkingNote[] _workingNotes = [];

    /// <summary>只有助手明确报告受阻后才在新的一帧进入诊断。未核验的交接优先。</summary>
    private bool _diagnosisRequested;

    /// <summary>只随一次有效的诊断请求消费，不延续到后续观察、重试或核验。</summary>
    private bool _pauseNextDiagnosis;

    /// <summary>为本次独立诊断和后续核验保留同一份受阻报告。回到巡查后不再提供。</summary>
    private StallReport? _reportedStall;

    /// <summary>本步最近一条建议的交接结果独立于模型观察。只由消费回执的后台线程修改。</summary>
    private HandoffStatus? _lastHandoff;

    /// <summary>观察线程持有最后一次成功加载或提交的跨局经验快照。</summary>
    private ExperienceContext? _experiences;

    /// <summary>最近一次成功观察的耗时，供助手估计复查用时，绝不直接改变等待时长。</summary>
    private double? _previousReviewSeconds;

    /// <summary>助手已核对为失败的最近一次交接。切换步骤或前置后只可通过历史回看。</summary>
    private ProgressNote? _lastFailedAttempt;

    /// <summary>当前步骤开始前的回执总数。等待及未交接的建议不计入。</summary>
    private int _deliveredBeforeStep;

    /// <summary>只从同一任务的本地记忆恢复会话编号，检索词和模型不能指定其他会话。</summary>
    private readonly HashSet<Guid> _guideRuns = [];

    /// <summary>从当前工作者首次接收的画面开始比较，不将接管前的图作为移动起点。</summary>
    private int? _firstFrame;

    /// <summary>独立的停用令牌，随游戏停止一起取消。</summary>
    private readonly CancellationTokenSource _stop;

    /// <summary>只保护观察的登记和取消。持锁时不执行网络、工具或回调。</summary>
    private readonly Lock _reviewGate = new();

    /// <summary>当前助手请求的取消源。与游戏推理、已交接的建议和普通等待相互独立。</summary>
    private volatile CancellationTokenSource? _review;

    /// <summary>给采集线程的单次建议。</summary>
    private Ticket? _pending;

    /// <summary>只在后台准备好时申请下一帧，避免每帧计算签名。</summary>
    private int _sampleRequested = 1;

    /// <summary>后台主动申请的新画面或等待交接的建议。</summary>
    internal bool NeedsFrame => Volatile.Read(ref _sampleRequested) != 0 || Volatile.Read(ref _pending) is not null;

    /// <summary>只由推理线程维护，复用助手最近一次实际取图的签名，不另存图像。</summary>
    private int[] _observationSignature = [];

    /// <summary>与参考签名同时更新，只保留当前取图的颜色分布。</summary>
    private int[] _observationColors = [];

    /// <summary>图像压缩后缩小到这一字节数时核对一次，避免逐帧计算或反复测同一段加载画面。</summary>
    private int _probeBytes;

    /// <summary>取图后首次增大到两倍时复查签名。只使用原始取图的大小，不以中途缩小的画面为基准。</summary>
    private int _sampleBytes;

    /// <summary>只在助手尚未答复时检查由低细节画面返回现场的变化。</summary>
    private bool CheckReturn(int bytes) => _sampleBytes > 0 && bytes / 2 >= _sampleBytes && _review is not null;

    /// <summary>上次取图后首次由签名核实的中途转场。模型重新取图时清除。</summary>
    private int? _transitionFrame;

    /// <summary>大小变化仅触发采样。是否过期仍由画面签名判定。</summary>
    internal bool NeedsSignature(int bytes) => NeedsFrame || bytes > 0 && (bytes <= _probeBytes || CheckReturn(bytes));

    /// <summary>等待本轮模型回执的建议。</summary>
    private Ticket? _inflight;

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
        // 在后台载入记忆之前就要防止首个推理请求超前。没有需要复核的任务立即解除。
        if (context.CheckResume && context.CanAppend && settings.Enabled && settings.AllowTimedWait && settings.AllowIntervention)
            _inspection = new(context.Clock.Now, context.Clock.Now + 20);
        Completion = Task.Run(() => RunAsync(_stop.Token));
    }

    /// <summary>停止后可等待后台清理，用于无游戏回放。</summary>
    internal Task Completion { get; }

    /// <summary>返回最近完成的观察结果。</summary>
    internal SupervisorStatus Status => _status with
    {
        Delivered = Volatile.Read(ref _delivered), WaitRemainingSeconds = WaitRemainingSeconds,
        AdvisorInControl = ControlsInput, ControlExpired = _inspection is { Control: not null } control && control.End <= _context.Clock.Now,
    };

    /// <summary>仅在建议通过场景校验后写入。使用单调时间，不受系统时间校正影响。</summary>
    private volatile WaitWindow? _wait;

    /// <summary>助手明确要求停下并取新图时的临时等待。与已交接的普通等待和复查独立。</summary>
    private volatile WaitWindow? _inspection;

    /// <summary>动作到期只撤销操作能力，保持空输入直到显式交还或工作者终止。</summary>
    internal bool ControlsInput => !_stop.IsCancellationRequested && _inspection?.Control is not null;

    /// <summary>只报告真实有效期。是否允许恢复实时输入单独由 ControlsInput 表示。</summary>
    internal double WaitRemainingSeconds
    {
        get
        {
            if (_stop.IsCancellationRequested) return 0;
            var window = _wait;
            var inspection = _inspection;
            if (window is null && inspection is null) return 0;
            var now = _context.Clock.Now;
            var remaining = window is not null && now >= window.Start ? window.End - now : 0;
            return Math.Max(0, Math.Max(remaining, inspection is null ? 0 : inspection.End - now));
        }
    }

    /// <summary>异步取消，不在主线程运行 HTTP 的取消回调。</summary>
    internal void Stop()
    {
        _ = _stop.CancelAsync();
        CancelReview();
        _frames.Writer.TryComplete();
        _ = Completion.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }

    /// <summary>只标记当前观察过期。取消回调在后台执行，采集线程不等待外部服务。</summary>
    private void CancelReview()
    {
        lock (_reviewGate) _ = _review?.CancelAsync();
    }

    /// <summary>核对等长的非空签名。用均方根识别大块面板切换，平均绝对差排除小面积闪动。</summary>
    private static bool SceneChanged(int[] reference, int[] colors, Sample current)
    {
        const double limit = 255 * ActionContinuity.SceneChangeMotion;
        var signature = current.Signature;
        long absolute = 0, squared = 0;
        for (var i = 0; i < signature.Length; i++)
        {
            var delta = (long)signature[i] - reference[i];
            absolute += Math.Abs(delta);
            squared += delta * delta;
        }
        if (absolute <= signature.Length * (limit / 2)) return false;
        if (squared > signature.Length * limit * limit) return true;

        // 灰度变化中等时，区分画面内的移动和调色完全不同的新界面。采样规模不同时只用灰度。
        if (colors.Length == 0 || colors.Length != current.Colors.Length) return false;
        long before = 0, after = 0, overlap = 0;
        for (var i = 0; i < colors.Length; i++)
        {
            before += colors[i];
            after += current.Colors[i];
            overlap += Math.Min(colors[i], current.Colors[i]);
        }
        return before == after && overlap * 5 < before;
    }

    /// <summary>非阻塞发布帧，且仅在画面相近时领取建议。</summary>
    internal AdvisorHint? Offer(byte[] jpeg, int[] signature, int frameId = 0, double? capturedAt = null, int[]? colors = null)
    {
        if (_stop.IsCancellationRequested)
        {
            return null;
        }

        var sample = new Sample(jpeg, signature, _context.Clock.Now, frameId, capturedAt ?? _context.Clock.UnixNow, colors ?? []);
        if (Interlocked.Exchange(ref _sampleRequested, 0) != 0)
        {
            _observationSignature = signature;
            _observationColors = sample.Colors;
            _transitionFrame = null;
            _sampleBytes = _context.CanAppend ? jpeg.Length : 0;
            _probeBytes = _sampleBytes / 2;
            _frames.Writer.TryWrite(sample);
        }
        var ticket = Interlocked.Exchange(ref _pending, null);
        if (ticket is null)
        {
            var returned = CheckReturn(jpeg.Length);
            if (jpeg.Length == 0 || !returned && jpeg.Length > _probeBytes) return null;
            if (returned) _sampleBytes = 0;
            else _probeBytes = jpeg.Length / 2;
            if (signature.Length > 0 && signature.Length == _observationSignature.Length &&
                SceneChanged(_observationSignature, _observationColors, sample))
            {
                _transitionFrame = frameId;
                _probeBytes = _sampleBytes = 0;
                // 暂停中由操作触发的过场仍使旧帧失效，但允许原助手重新取图核验。
                if (returned && !ControlsInput && !(_inspection is { ForStep: true } held && held.End > _context.Clock.Now))
                    CancelReview();
            }
            return null;
        }
        _probeBytes = _sampleBytes = 0;
        // 普通诊断按原流程结束。逐步接管在交还的现场校验通过之前仍独占输入。
        if (!ControlsInput) _inspection = null;
        if (signature.Length == 0 || signature.Length != ticket.Frame.Signature.Length)
        {
            ticket.Receipt.TrySetResult((sample, "画面签名不可用，建议未送达。", false));
            return null;
        }

        if (_transitionFrame is { } transition)
        {
            ticket.Receipt.TrySetResult((sample, $"交接前画面已改变（中途第 {transition} 帧），建议未送达。", false));
            return null;
        }

        if (SceneChanged(ticket.Frame.Signature, ticket.Frame.Colors, sample) || _stop.IsCancellationRequested)
        {
            ticket.Receipt.TrySetResult((sample, "交接前画面已改变，建议未送达。", false));
            return null;
        }

        if (ticket.ReleaseControl)
        {
            _inspection = null;
            if (ticket.Hint.Text.Length == 0 && ticket.Review is null)
            {
                ticket.Receipt.TrySetResult((sample, null, false));
                return null;
            }
        }

        if (ticket.WaitSeconds is { } seconds)
        {
            _wait = new(sample.Time, sample.Time + seconds);
            ticket.Receipt.TrySetResult((sample, null, false));
            return null;
        }
        if (ticket.Review is { } request && ticket.Hint.Text.Length == 0)
        {
            // 单纯预约不写入游戏上下文，也不取消其他等待。
            var last = History.LastExecuted(request.Key);
            _watch = new(request, sample.Id, ticket.Frame.Id > 0 && last >= ticket.Frame.Id && last < sample.Id ? last : null);
            ticket.Receipt.TrySetResult((sample, null, false));
            return null;
        }
        _wait = null;
        // 副本共享同一回执，保留实际携带建议发起请求的帧号。
        Interlocked.Exchange(ref _inflight, ticket with { Frame = sample });
        return ticket.Hint;
    }

    /// <summary>拒绝来自上一代工作者或不同请求的回执。</summary>
    internal void Acknowledge(AdvisorHint hint, bool accepted = true)
    {
        var ticket = Volatile.Read(ref _inflight);
        if (ticket is null || !ReferenceEquals(ticket.Hint, hint) || _stop.IsCancellationRequested ||
            !ReferenceEquals(Interlocked.CompareExchange(ref _inflight, null, ticket), ticket)) return;
        if (!accepted)
        {
            ticket.Receipt.TrySetResult((ticket.Frame, "模型请求未确认，建议送达情况未知。", true));
            return;
        }
        if (ticket.Review is { } request)
            _watch = new(request, ticket.Frame.Id);
        else if (_settings.AllowTimedWait && ticket.ReviewAfter is >= 0 and < double.PositiveInfinity &&
            ticket.ReviewHold is > 0 and < double.PositiveInfinity)
        {
            var start = _context.Clock.Now + ticket.ReviewAfter.Value;
            var end = start + ticket.ReviewHold.Value;
            if (double.IsFinite(end)) _wait = new(start, end, ForReview: true);
        }
        Interlocked.Increment(ref _delivered);
        ticket.Receipt.TrySetResult((ticket.Frame, null, true));
    }

    /// <summary>取最近一次进入该步骤的依据，跳过后续重复确认。明确清空、完成或本局已有变更都阻止旧任务出现。</summary>
    internal static PriorStep? PreviousStep(IReadOnlyList<ProgressNote> history, string run)
    {
        PriorStep? prior = null;
        string? source = null;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var note = history[i];
            if (note.State == "complete") break;
            if (note.TaskUpdate is not { Task: not null } update || string.IsNullOrWhiteSpace(update.Reason)) continue;
            var text = update.Task.Trim();
            if (string.IsNullOrEmpty(note.Run) || note.Run == run || text.Length == 0 ||
                prior is not null && (note.Run != source || prior.StepText != text)) break;
            source = note.Run;
            prior = new(text, update.Reason, note.At);
        }
        return prior;
    }

    /// <summary>从跟踪记录提取切换前的步骤，区分本局和以前运行的帧号。完整历史仍按需查阅。</summary>
    internal static TaskMarker? PreviousTask(IReadOnlyList<ProgressNote> history, string current)
    {
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var note = history[i];
            if (note.State == "complete") break;
            if (note.TaskUpdate is not { Task: not null } update || string.IsNullOrWhiteSpace(update.Reason)) continue;
            var step = update.Task.Trim();
            if (step.Length == 0) break;
            if (step != current && note.Run is { Length: > 0 } run && note.FrameId is > 0)
                return new(step, run, note.FrameId.Value);
        }
        return null;
    }

    /// <summary>读取当前作用域中助手最后一次明确变更。普通换步和单次行动成功都不结束任务线。</summary>
    internal static TaskFocus? ActiveTask(List<ProgressNote> history) =>
        history.FindLast(n => n.FocusUpdate is not null)?.FocusUpdate is
            { Action: "start" or "advance" } focus ? focus : null;

    /// <summary>只返回同任务、同一次连续运行中有实际后继步骤的区间，不能把重启或放弃当成推进。</summary>
    internal static EarlierTransition? PriorTransition(List<ProgressNote> history, string current, string? task)
    {
        if (string.IsNullOrWhiteSpace(task) || string.IsNullOrWhiteSpace(current)) return null;
        EarlierTransition? found = null;
        string? run = null, name = null;
        int entry = 0, last = 0;
        for (var i = 0; i < history.Count; i++)
        {
            var n = history[i];
            if (n.Run != run || n.State == "complete") { run = n.Run; entry = 0; name = null; }
            if (n.FocusUpdate is { } change)
            {
                name = change.Action is "start" or "advance" ? change.Name : null;
                if (change.Action == "start" || name != task) entry = 0;
            }
            if (name != task || string.IsNullOrWhiteSpace(run) || n.FrameId is not > 0 || n.State == "attempt") continue;
            var frame = n.FrameId.Value;
            if (n.TaskUpdate is { Task: not null } update && !string.IsNullOrWhiteSpace(update.Reason))
            {
                var step = update.Task.Trim();
                if (step == current)
                {
                    if (entry == 0) entry = frame;
                }
                else
                {
                    if (entry > 0 && step.Length > 0 && last >= entry && last < frame)
                        found = new(run, current, entry, last, frame, step, i + 1, n.InputFrames);
                    entry = 0;
                }
            }
            if (entry > 0) last = frame;
        }
        return found;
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
            if (ActiveTask(history) is null) _inspection = null;
            LoadExperiences();
            if (_settings.SearchEnabled && _settings.Provider is SearchProvider.Community or SearchProvider.Unified)
                _unverifiedStep = PreviousStep(history, History.Run);
            // 原图回看和检索结果复用使用同一份按游戏、目标、端点及模型隔离的历史白名单。
            foreach (var run in history.Select(n => n.Run).Append(History.Run))
                if (Guid.TryParseExact(run, "N", out var id)) _guideRuns.Add(id);

            double? reviewAfter = null;
            await foreach (var frame in _frames.Reader.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                // 并行采集的这一帧可能早于刚确认的动作。只重取一次，保持原暂停截止时间。
                if (reviewAfter is { } completed && frame.At <= completed)
                {
                    reviewAfter = null;
                    Volatile.Write(ref _sampleRequested, 1);
                    continue;
                }
                var delay = TimeSpan.FromMilliseconds(_context.IntervalMs);
                var prior = _wait;
                try
                {
                    var next = await AnalyzeAsync(frame, history, token);
                    if (next is >= 0 && next.Value < TimeSpan.MaxValue.TotalSeconds)
                        delay = TimeSpan.FromSeconds(next.Value);
                    failures = 0;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref _pending, null);
                    _status = _status with { Phase = "error" };
                    failures = Math.Min(failures + 1, 3);
                }
                finally
                {
                    if (!ControlsInput) _inspection = null;
                    // 交接后有可能已经安排了下一次复查。只释放进入本轮时的复查，保留新的计时和普通等待。
                    if (prior is { ForReview: true } && ReferenceEquals(prior, _wait)) _wait = null;
                }

                var remaining = WaitRemainingSeconds;
                if (remaining > 0 && remaining < delay.TotalSeconds) delay = TimeSpan.FromSeconds(remaining);
                if (failures > 0)
                {
                    _watch = null;
                    delay = TimeSpan.FromMilliseconds(_context.IntervalMs << failures);
                }
                reviewAfter = await WaitForObservationAsync(delay, token);
                if (_pauseNextDiagnosis)
                {
                    _pauseNextDiagnosis = false;
                    reviewAfter = await PauseForDiagnosisAsync(token);
                }
                Volatile.Write(ref _sampleRequested, 1);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // 停止、失焦与切换配置属于正常退出。
        }
    }

    /// <summary>后台等松键回执后才请求诊断首图。回执超时恢复实时观察，不能把未确认的画面标成静止。</summary>
    private async Task<double?> PauseForDiagnosisAsync(CancellationToken token)
    {
        var now = _context.Clock.Now;
        var released = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inspection = new(now, now + InspectionSeconds, Released: released);
        try { return await released.Task.WaitAsync(TimeSpan.FromSeconds(6), token); }
        catch (TimeoutException)
        {
            _inspection = null;
            return null;
        }
    }

    /// <summary>只返回本次首个命中批次的完成时间。定时到达或回看此前输入时照常取图。</summary>
    private async Task<double?> WaitForObservationAsync(TimeSpan delay, CancellationToken token)
    {
        var watch = _watch;
        _inputReview = watch is null ? null : new(watch.Request.Key, null);
        try
        {
            // 助手思考时游戏仍在运行。错过的输入只提前取新图，不追溯暂停，也不计作新建议的执行结果。
            if (watch?.DuringReviewActionId is { } id)
            {
                _inputReview = new(watch.Request.Key, null, id);
                return null;
            }
            var chunk = TimeSpan.FromMilliseconds(int.MaxValue);
            while (delay > TimeSpan.Zero)
            {
                var part = delay > chunk ? chunk : delay;
                if (watch is null) await Task.Delay(part, token);
                else
                {
                    try
                    {
                        var hit = await watch.Hit.Task.WaitAsync(part, token);
                        _inputReview = new(watch.Request.Key, hit.Id);
                        var end = hit.At + watch.Request.HoldSeconds;
                        if (watch.Request.HoldSeconds > 0 && double.IsFinite(end) && WaitRemainingSeconds == 0)
                            _wait = new(hit.At, end, ForReview: true);
                        return hit.CompletedAtUnix;
                    }
                    catch (TimeoutException) { /* 本段未命中，剩余时间仍使用原订阅。 */ }
                }
                delay -= part;
            }
            return null;
        }
        finally { _watch = null; }
    }

    /// <summary>一次只执行一轮观察。即使外部服务忽略取消，过期回复也不能进入记忆或交接流程。</summary>
    private async Task<Assessment?> AssessCurrentAsync(AdvisorInput input, CancellationToken token)
    {
        using var review = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (_reviewGate) _review = review;
        Assessment result;
        try { result = await _context.Model.AssessAsync(_settings, input, review.Token); }
        catch (OperationCanceledException) when (review.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return null;
        }
        finally { lock (_reviewGate) _review = null; }
        token.ThrowIfCancellationRequested();
        return review.IsCancellationRequested ? null : result;
    }

    /// <summary>将历史和采集接口交给模型；只交接显式提交的游戏建议。</summary>
    private async Task<double?> AnalyzeAsync(Sample frame, List<ProgressNote> history, CancellationToken token)
    {
        var resuming = _firstFrame is null && _context.CheckResume && WaitRemainingSeconds > 0 && ActiveTask(history) is not null;
        var first = _firstFrame ??= frame.Id;
        var snapshot = History.Snapshot(history, frame.Id, first, frame.At);
        var started = _context.Clock.Now;
        var lease = new StepLease();
        // 更新当前图时同步刷新历史和建议的参考签名，旧画面不再参与场景比较。
        async Task<AdvisorView> Refresh(CancellationToken cancel)
        {
            Volatile.Write(ref _sampleRequested, 1);
            frame = await _frames.Reader.ReadAsync(cancel).ConfigureAwait(false);
            snapshot = History.Snapshot(history, frame.Id, first, frame.At);
            return new(frame.Jpeg, frame.Id, frame.At, snapshot, null,
                _inspection is { } active ? Math.Max(0, active.End - _context.Clock.Now) : null,
                WaitRemainingSeconds, Math.Round(Math.Max(0, _context.Clock.Now - started), 2));
        }

        // 显式看新图或检索引发的刷新不沿用上一步鼠标位置。动作自己的结果图仍可核验 point。
        Task<AdvisorView> Inspect(CancellationToken cancel)
        {
            if (lease.Closed) throw new InvalidOperationException("This review has ended.");
            lease.Point = null;
            return Refresh(cancel);
        }

        // 只停本局输入并读新图，不携带旧画面上的任何操作。时限从工具调用时开始。
        Task<AdvisorView> RefreshWithHold(double seconds, CancellationToken cancel)
        {
            token.ThrowIfCancellationRequested();
            cancel.ThrowIfCancellationRequested();
            if (lease.Closed) throw new InvalidOperationException("This review has ended.");
            var now = _context.Clock.Now;
            if (seconds < 0 || !double.IsFinite(now + seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
            // 普通取景与接管分开。刷新使旧指针失效，续时不缩短现有期限，也不能复活过期命令。
            if (_inspection is { Control: not null } active)
            {
                lease.Point = null;
                if (seconds > 0 && active.End > now)
                    _inspection = active with { End = Math.Max(active.End, now + seconds) };
            }
            else _inspection = seconds == 0 ? null : new(now, now + seconds);
            return Refresh(cancel);
        }

        var lastDelivery = history.FindLast(n => n.Run == History.Run && n.State == "attempt");
        var stepDeliveries = Volatile.Read(ref _delivered) - _deliveredBeforeStep;
        var control = _inspection is { Control: { } owner } window
            ? owner with { Expired = window.End <= started, ElapsedSeconds = Math.Max(0, started - owner.StartedAt) } : null;
        var reviewPhase = control is not null ? AdvisorPhase.Diagnose : stepDeliveries > 0 && lastDelivery?.Outcome == "pending"
            ? AdvisorPhase.Verify : _diagnosisRequested || resuming ? AdvisorPhase.Diagnose : AdvisorPhase.Watch;
        var currentTask = History.Track(null, token);
        // 只给真正的受阻诊断创建本轮能力，普通观察和核验均不可操作。
        var canStep = !resuming && reviewPhase == AdvisorPhase.Diagnose && _context.CanAppend && _settings.Enabled &&
            _settings.AllowTimedWait && _settings.AllowIntervention;
        // 只允许本次诊断调用。跨轮保留现场记录，不沿用指针或任务委托。
        Task<StepReceipt> Step(GameStep request, CancellationToken cancel) =>
            PerformStepAsync(request, lease, frame, Refresh, cancel);
        var focus = ActiveTask(history);
        var priorTransition = reviewPhase == AdvisorPhase.Diagnose
            ? PriorTransition(history, currentTask.Length > 0 ? currentTask : _unverifiedStep?.StepText ?? "", focus?.Name)
            : null;
        var input = new AdvisorInput(_context.Game, _context.Goal, frame.Jpeg, snapshot,
            _prefetch, frame.Id, frame.At, _settings.SearchEnabled ? _context.Search : null, Inspect,
            _context.CanAppend, _context.CanReplan, currentTask, History.Prerequisite,
            History.Unread(snapshot),
            history.FindLast(n => n.Run == History.Run && n.State != "attempt"),
            lastDelivery, WaitRemainingSeconds, _guideReference, _guideRuns,
            _lastFailedAttempt,
            History.TrackedTaskFrameId, _context.SessionReference, History.TaskStart,
            null, _context.AllowReferenceUpdates, _lastStepSearch,
            _stepMemory, stepDeliveries, _previousSiteMatch, _unverifiedStep,
            _previousReviewSeconds, _settings.Enabled && _settings.AllowTimedWait && _context.CanAppend ? RefreshWithHold : null,
            _sessionMemory, _inputReview, _experiences, _workingNotes, reviewPhase, PreviousTask(history, currentTask),
            reviewPhase == AdvisorPhase.Watch ? null : _reportedStall, _lastHandoff, History.PendingGoal,
            focus, _board, canStep ? Step : null, resuming, priorTransition,
            DiagnosisPaused: reviewPhase == AdvisorPhase.Diagnose &&
                _inspection is { Released.Task.IsCompletedSuccessfully: true } pause && pause.End > _context.Clock.Now,
            BoardHistory: _boardHistory, Control: control);
        Assessment? result;
        try { result = await AssessCurrentAsync(input, token); }
        finally { lease.Closed = true; }
        if (result is null) return 0;
        token.ThrowIfCancellationRequested();
        _previousReviewSeconds = Math.Round(Math.Max(0, _context.Clock.Now - started), 2);
        var trackedTask = History.Track(result.TaskUpdate, token, snapshot.Index.Decisions.Count,
            result.TaskUpdate is null ? null : new HistoryFrame(frame.Id, frame.At, frame.Jpeg), result.Evidence,
            result.State == "progress" ? result.GoalChange : null, result.GoalUpdate);
        _prefetch = result.NextRead;
        if (result.WorkingNotes is { } notes) _workingNotes = notes;
        if (result.TaskUpdate is not null || result.State == "complete" || trackedTask.Length > 0) _unverifiedStep = null;
        // 在交接本轮新建议之前划分步骤。重复报出原文不会抹掉已核实的信息。
        var stepChanged = trackedTask != input.TrackedTask || History.Prerequisite != input.Prerequisite;
        CommitBoard(input, result, trackedTask);
        // 切错任务同样会使步骤文字变化，不能因此吞掉助手明确要求的失败复诊。
        var releasing = ControlsInput && !string.IsNullOrWhiteSpace(result.ReleaseControl) &&
            !string.IsNullOrWhiteSpace(result.Evidence);
        var continuing = ControlsInput && !releasing;
        _diagnosisRequested = result.RequestDiagnosis && reviewPhase != AdvisorPhase.Diagnose &&
            (reviewPhase != AdvisorPhase.Verify || result.Outcome == "failed" ||
                result.Outcome == "success" && result.State != "complete" && _settings.AllowIntervention && _settings.AllowTimedWait);
        if (_diagnosisRequested)
            _reportedStall = new(frame.Id, frame.At, result.Evidence);
        else if (reviewPhase == AdvisorPhase.Watch || stepChanged ||
            reviewPhase == AdvisorPhase.Verify && result.Outcome != "unknown" ||
            reviewPhase == AdvisorPhase.Diagnose && !continuing && string.IsNullOrWhiteSpace(result.Hint))
            _reportedStall = null;
        if (stepChanged)
        {
            if (!_diagnosisRequested) _lastHandoff = null;
            _stepMemory = null;
            _deliveredBeforeStep = Volatile.Read(ref _delivered);
        }
        if (result.StepMemory is { } memory)
            _stepMemory = string.IsNullOrWhiteSpace(memory) ? null : memory.Trim();
        if (trackedTask.Length == 0 || result.State == "complete") _stepMemory = null;
        if (result.SessionMemory is { } shared)
            _sessionMemory = string.IsNullOrWhiteSpace(shared) ? null : shared.Trim();
        _lastStepSearch = result.Lookup ?? (trackedTask == input.TrackedTask &&
            History.Prerequisite == input.Prerequisite ? _lastStepSearch : null);
        // 检索期间可能已换步。只有与实际追踪文字相同的小节可以留在下一次观察里。
        if (_lastStepSearch?.Passages is not null && (trackedTask.Length == 0 || History.Prerequisite != input.Prerequisite ||
            result.State == "complete" || !string.Equals(trackedTask, _lastStepSearch.StepText, StringComparison.Ordinal)))
            _lastStepSearch = _lastStepSearch with { Passages = null };
        _previousSiteMatch = result.State == "complete" ? null : result.Lookup?.Match ?? _previousSiteMatch;
        _guideReference = result.State == "complete" || result.TaskUpdate is { Task: var task } && string.IsNullOrWhiteSpace(task)
            ? null : result.GuideReference;
        var phase = result.State is "progress" or "blocked" or "complete" ? result.State : "watching";
        Interlocked.Exchange(ref _pending, null);
        Ticket? ticket = null;
        var wait = _settings.AllowTimedWait && result.WaitSeconds is >= 0 and < double.PositiveInfinity
            ? result.WaitSeconds : null;
        var review = _settings.AllowTimedWait && wait is null && result.ReviewHoldSeconds is null &&
            result.ReviewOnInput is { Key.Length: > 0, HoldSeconds: >= 0 and < double.PositiveInfinity } requested &&
            KeyNames.TryCanonical(requested.Key, out var key) ? requested with { Key = key } : null;
        if (ControlsInput) wait = null;
        if (_context.CanAppend && !continuing && (releasing || wait is not null || review is not null || !string.IsNullOrWhiteSpace(result.Hint)))
        {
            var hint = new AdvisorHint(result.Hint, _context.CanReplan && result.Replan, result.TurnId);
            ticket = new Ticket(hint, frame, wait, result.NextObservationSeconds, result.ReviewHoldSeconds, review, releasing);
            Interlocked.Exchange(ref _pending, ticket);
        }

        _status = new(phase, !_context.CanAppend, result.Objective, result.Evidence, result.Plan,
            result.Hint, result.Outcome, result.Sources is { Length: > 0 } ? "retrieved" : "", result.Sources,
            MemoryError: _status.MemoryError, ReadCount: _status.ReadCount + result.ReadCount,
            SearchCount: _status.SearchCount + result.SearchCount, Goal: _context.Goal, TrackedTask: trackedTask);
        token.ThrowIfCancellationRequested();
        var updated = Remember(history, result, phase, frame.At, frame.Id, History.Run);
        // 只保留两次采样之间每个键的末次实际批次，不复制图片，也不纳入未来的动作。
        if (snapshot.Index.LastExecutedKeyFrame is { Count: > 0 } keys)
        {
            var before = input.PreviousObservation?.FrameId ?? 0;
            var delta = keys.Where(pair => pair.Value > before && pair.Value < frame.Id)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            if (delta.Count > 0) history[^1] = history[^1] with { InputFrames = delta };
        }
        if (stepChanged && !_diagnosisRequested || result.State == "complete") _lastFailedAttempt = null;
        else if (updated >= 0 && history[updated].Outcome == "failed") _lastFailedAttempt = history[updated];
        if (updated >= 0) Persist(updated + 1, history[updated], token);
        var recorded = Persist(history.Count, history[^1], token);
        if (_experiences is not null && result.ExperienceChanges is { } changes)
        {
            try
            {
                if (recorded && result.TurnId is { Length: > 0 } turn)
                    changes = LinkObservation(changes, turn, history.Count, result.Outcome);
                _context.Memory.SaveExperiences(_context.Game, changes, token);
                _experiences = _experiences with { Book = changes };
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                _status = _status with { MemoryError = true };
                LoadExperiences();
            }
        }
        // 单纯观察的间隔从最后一张实际画面起算。交接与复查仍从游戏收到建议之后起算。
        if (ticket is null)
        {
            if (continuing) return result.NextObservationSeconds ?? 0;
            if (_diagnosisRequested)
            {
                _pauseNextDiagnosis = result.PauseForDiagnosis && _settings.Enabled && _settings.AllowTimedWait && _context.CanAppend;
                return 0;
            }
            if (result.NextObservationSeconds is not { } interval || !(interval >= 0 && interval < TimeSpan.MaxValue.TotalSeconds))
                return null;
            return Math.Max(0, interval - Math.Max(0, _context.Clock.Now - frame.Time));
        }
        var (delivered, reason, requestedByClient) = await ticket.Receipt.Task.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (wait is null && ticket.Hint.Text.Length > 0)
            _lastHandoff = new(ticket.Hint.TurnId, frame.Id, delivered.Id,
                reason is null ? "delivered" : requestedByClient ? "unconfirmed" : "notSent", reason);
        if (reason is not null)
        {
            if (!ControlsInput) _reportedStall = null;
            history.Add(new(result.Objective, reason, result.Hint, "", "", "unknown", "undelivered",
                delivered.At, delivered.Id, History.Run, TurnId: result.TurnId, SourceFrameId: frame.Id, SourceAt: frame.At));
            Persist(history.Count, history[^1], token);
            _status = _status with { Hint = "", Evidence = reason };
            return 0;
        }
        if (wait is null && ticket.Hint.Text.Length > 0)
        {
            history.Add(new(result.Objective, "", "", ticket.Hint.Text, result.Expected, "pending", "attempt",
                delivered.At, delivered.Id, History.Run, TurnId: ticket.Hint.TurnId,
                SourceFrameId: frame.Id, SourceAt: frame.At));
            Persist(history.Count, history[^1], token);
            if (_wait is { } scheduled) return Math.Max(0, scheduled.Start - _context.Clock.Now);
        }
        return result.NextObservationSeconds;
    }

    /// <summary>经验文件损坏时不开放读写工具，普通观察和历史仍可使用。</summary>
    private void LoadExperiences()
    {
        try { _experiences = _context.Memory.LoadExperiences(_context.Game, _scope); }
        catch (Exception)
        {
            _experiences = null;
            _status = _status with { MemoryError = true };
        }
    }

    /// <summary>最新观察写入成功后才填入编号。保留调用工具时的帧，避免后续刷新把来源移到另一张图。</summary>
    private static ExperienceBook LinkObservation(ExperienceBook book, string turn, int observationId, string outcome)
    {
        return book with
        {
            Entries = book.Entries.Select(entry => entry with
            {
                Evidence = entry.Evidence.Select(e => e.TurnId == turn && e.ObservationId is null && e.Action is null
                    ? e with { ObservationId = observationId, Outcome = outcome } : e).ToArray(),
            }).ToArray(),
        };
    }

    /// <summary>以追加方式保存观察；存储故障不能阻断模型操作。</summary>
    private bool Persist(int id, ProgressNote note, CancellationToken token)
    {
        try
        {
            _context.Memory.Append(_scope, id, note, token);
            return true;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            _status = _status with { MemoryError = true };
            return false;
        }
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
            result.TaskUpdate, result.TurnId, result.Citations, result.GoalChange, FocusUpdate: result.FocusUpdate));
        return updated;
    }
}
