using System.Text.Json.Nodes;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;

namespace LumineDesk.Core.Agent;

/// <summary>单次游戏会话的只读工具数据源。只记录模型动作，绝不采集用户输入。</summary>
internal sealed class SessionHistory(long? imageBudget = null)
{
    /// <summary>短锁只保护引用和索引，不在锁内编码、联网或读写文件。</summary>
    private readonly object _gate = new();
    /// <summary>按观察编号提交的完整执行批次。</summary>
    private readonly List<ExecutedBatch> _actions = [];
    /// <summary>向上滚动的历史查询名，不参与执行。</summary>
    private const string WheelUp = "WheelUp";
    /// <summary>向下滚动的历史查询名，不参与执行。</summary>
    private const string WheelDown = "WheelDown";
    /// <summary>每个模型按键、鼠标按钮和滚轮方向最后出现的已执行批次，不含用户输入或未执行计划。</summary>
    private readonly Dictionary<string, int> _lastExecutedKeyFrame = new(StringComparer.Ordinal);
    /// <summary>只保留模型公开输出的决策字段，不复制完整请求与日志对象。</summary>
    private readonly List<DecisionRecord> _decisions = [];
    /// <summary>复用已编码的 JPEG，按字节淘汰最早的帧。</summary>
    private readonly Queue<HistoryFrame> _frames = new();
    /// <summary>当前帧缓存占用。</summary>
    private long _bytes;
    /// <summary>实际开始执行的批次，等待协调线程确认执行状态。</summary>
    private readonly Dictionary<int, IReadOnlyList<ActionSlice>> _started = [];
    /// <summary>过滤在切换助手前已经发出的推理，避免旧上下文流入新端点。</summary>
    private int _first = int.MaxValue;
    /// <summary>跨运行的观察可凭此区分同号画面。</summary>
    internal string Run { get; } = Guid.NewGuid().ToString("N");

    /// <summary>仅本局使用，跨暂停保留。旧工作者取消后不能再覆盖新观察的任务。</summary>
    private string _trackedTask = "";
    /// <summary>待核实的画面目标随本局历史跨接管保留，关闭助手或更换模型时释放。</summary>
    private PendingGoal? _pendingGoal;
    /// <summary>新观察只取得不可变快照，不会沿用上一轮的建议或控制权。</summary>
    internal PendingGoal? PendingGoal { get { lock (_gate) return _pendingGoal; } }
    /// <summary>引入当前任务原文的观察帧，复用已有 JPEG，禁止同名复述覆盖它。</summary>
    private HistoryFrame? _taskFrame;
    /// <summary>任务首次写入时保存的少量文字，用于回看起点，不保留像素。</summary>
    private TaskOrigin? _taskStart;
    /// <summary>图像预算紧张时仍可提供起点依据，重复汇报不修改记录。</summary>
    internal TaskOrigin? TaskStart { get { lock (_gate) return _taskStart; } }
    /// <summary>最近一次采集的图片预算，任务来源帧和滚动历史合用。</summary>
    private long _frameBudget = imageBudget ?? long.MaxValue;

    /// <summary>只在实际保留原图时提供给助手查阅。</summary>
    internal int? TrackedTaskFrameId { get { lock (_gate) return _taskFrame?.Id; } }
    /// <summary>由模型显式确认的前置条件，暂停期间保留。</summary>
    private string _prerequisite = "";
    /// <summary>已成功观察的决策数量，暂停恢复时延续游标。</summary>
    private int _reviewed;

    /// <summary>返回本局尚未交给助手的新决策。</summary>
    internal DecisionRecord[] Unread(IAdvisorHistory snapshot)
    {
        var count = snapshot.Index.Decisions.Count - Volatile.Read(ref _reviewed);
        return count > 0 ? snapshot.Read(new("decisions", count)).Decisions ?? [] : [];
    }

    /// <summary>本局主任务临时受阻时仍保留原任务。</summary>
    internal string Prerequisite { get { lock (_gate) return _prerequisite; } }

    /// <summary>读取当前任务，或应用带依据的显式变更。普通建议和临时目标均不影响它。</summary>
    internal string Track(TaskUpdate? update, CancellationToken token, int? reviewed = null, HistoryFrame? source = null,
        string? evidence = null, string? goalChange = null, PendingGoal? goalUpdate = null)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (reviewed.HasValue) Volatile.Write(ref _reviewed, reviewed.Value);
            // 与任务变更在同一次已接受的观察中提交。省略时保留，终态只能由助手明确报告。
            if (goalUpdate is { Status: "pending" }) _pendingGoal = goalUpdate;
            else if (goalUpdate is { Status: "completed" or "obsolete" }) _pendingGoal = null;
            if (update is { Task: not null } && !string.IsNullOrWhiteSpace(update.Reason))
            {
                var task = update.Task.Trim();
                if (_trackedTask != task)
                {
                    _trackedTask = task;
                    _taskStart = task.Length > 0 && source is { Id: > 0 }
                        ? new(source.Id, source.At, string.IsNullOrWhiteSpace(evidence) ? update.Reason : evidence,
                            string.IsNullOrWhiteSpace(goalChange) ? null : goalChange.Trim())
                        : null;
                    _taskFrame = task.Length > 0 && source is { Id: > 0, Jpeg.Length: > 0 } ? source : null;
                    TrimFrames();
                }
                // 前置切换时保留原任务的起始时间，但不再预送旧阶段的进度。
                else if (_taskStart is not null && update.Prerequisite is { } next && next.Trim() != _prerequisite)
                    _taskStart = _taskStart with { GoalChangeAtStart = null };
                _prerequisite = _trackedTask.Length == 0 ? "" : update.Prerequisite?.Trim() ?? _prerequisite;
            }
            return _trackedTask;
        }
    }

    /// <summary>高负载阈值前优先沿用原预算。余量较少时按实际剩余内存缩减，耗尽时只保留当前帧。</summary>
    internal static long FrameBudget(long threshold, long load, long total, int currentBytes)
    {
        var headroom = Math.Max(0, Math.Min(threshold, total) - load);
        var free = Math.Max(0, total - load);
        return Math.Max(currentBytes, Math.Max(headroom / 32, free / 128));
    }

    /// <summary>记录模型输入图，与动作及决策统一为一开始的编号。</summary>
    internal void Capture(int index, double at, byte[] jpeg)
    {
        if (index < 0 || jpeg.Length == 0) return;
        // 按 .NET 最近报告的内存余量动态收缩。仅回放测试传入固定预算。
        var memory = GC.GetGCMemoryInfo();
        var budget = imageBudget ?? FrameBudget(memory.HighMemoryLoadThresholdBytes, memory.MemoryLoadBytes,
            memory.TotalAvailableMemoryBytes, jpeg.Length);
        if (jpeg.Length > budget) return;
        lock (_gate)
        {
            _first = Math.Min(_first, index);
            _frames.Enqueue(new(index + 1, at, jpeg));
            _bytes += jpeg.Length;
            _frameBudget = budget;
            TrimFrames();
        }
    }

    /// <summary>同一张图在队列中时只计一次。来源已离开队列后可淘汰中间帧，始终保留最新采集。</summary>
    private void TrimFrames()
    {
        if (_taskFrame?.Jpeg.Length > _frameBudget) _taskFrame = null;
        while (_frames.TryPeek(out var first))
        {
            var retained = _taskFrame is { } source && source.Id < first.Id ? source.Jpeg.Length : 0;
            if (_bytes + retained <= _frameBudget) break;
            if (_frames.Count == 1)
            {
                _taskFrame = null;
                break;
            }
            _bytes -= _frames.Dequeue().Jpeg.Length;
        }
    }

    /// <summary>只暂存动作引用，批次被中断或丢弃时不计入已执行动作。</summary>
    internal void Started(int index, IReadOnlyList<ActionSlice> batch)
    {
        lock (_gate)
        {
            if (index >= _first) _started[index] = batch;
        }
    }

    /// <summary>仅查已确认执行的最近一次输入。批次号与助手看到的相同，从一开始。</summary>
    internal int? LastExecuted(string key)
    {
        lock (_gate) return _lastExecutedKeyFrame.TryGetValue(key, out var id) ? id : null;
    }

    /// <summary>在交接写入线程前提取执行字段。仅本次确实执行了指定按键时返回该批次编号。</summary>
    internal int? Commit(JsonObject record, string? reviewKey = null)
    {
        if (record.GetInt("observation_index") is not { } index) return null;
        var status = record.GetString("action_status") ?? "unknown";
        var thought = record.GetString("thought");
        var at = record.GetDouble("observation_captured_at_unix") ?? record.GetDouble("inference_started_at_unix") ?? 0;
        lock (_gate)
        {
            if (index < _first) return null;
            // 附加只供后台日志线程消费的运行标识，帧号与请求号在同一条执行记录中配对。
            if (record["transport_timing"]?["request_id"] is not null) record["advisor_run_id"] = Run;
            int? matched = null;
            if (_started.Remove(index, out var batch) && status == "executed")
            {
                var trace = record["action_continuity"] as JsonObject;
                var extension = trace?["extension"] as JsonObject;
                var held = (extension?["held_keys"] as JsonArray)?.Select(v => v!.GetValue<string>()).ToArray();
                if ((record["click_guard_frames"] ?? trace?["executed_frames"]) is JsonArray actual)
                {
                    // 自适应模式使用实际交接给窗口的切片，包含延长按键的单独时长。
                    batch = actual.Select(frame => new ActionSlice(frame![0]![0]!.GetValue<int>(),
                        frame[0]![1]!.GetValue<int>(), frame[0]![2]!.GetValue<int>(),
                        frame[1]!.AsArray().Select(k => k!.GetValue<string>()).ToArray())).ToArray();
                }
                var retained = (record["action_retained_keys"] as JsonArray)?.Select(v => v!.GetValue<string>()).ToArray();
                string[]? interrupted = null;
                if (batch.Count > 0 && _actions.Count > 0 && _actions[^1] is
                    { Slices.Count: > 0, RetainedKeys: { } previousKeys } previous && previous.Id == index)
                {
                    interrupted = previous.Slices[^1].Keys.Intersect(batch[0].Keys).Except(previousKeys).ToArray();
                }
                _actions.Add(new(index + 1, record.GetDouble("action_started_at_unix") ?? at,
                    record.GetDouble("action_finished_at_unix"), batch, held, extension?.GetDouble("duration_ms"),
                    retained, interrupted));
                foreach (var slice in batch)
                {
                    foreach (var key in slice.Keys) _lastExecutedKeyFrame[key] = index + 1;
                    if (slice.Wheel != 0) _lastExecutedKeyFrame[slice.Wheel > 0 ? WheelUp : WheelDown] = index + 1;
                }
                if (held is not null && extension?.GetDouble("duration_ms") is > 0)
                    foreach (var key in held) _lastExecutedKeyFrame[key] = index + 1;
                if (reviewKey is not null && _lastExecutedKeyFrame.GetValueOrDefault(reviewKey) == index + 1)
                    matched = index + 1;
            }

            if (!string.IsNullOrWhiteSpace(thought))
            {
                _decisions.Add(new(index + 1, at, thought, status));
            }
            return matched;
        }
    }

    /// <summary>冻结本次可读范围。新动作在下一次观察可见。文字观察仅由后台消费者更新。</summary>
    internal IAdvisorHistory Snapshot(List<ProgressNote> notes, int currentFrame, int firstFrame = 0, double at = 0)
    {
        lock (_gate)
        {
            var frames = _frames.Where(f => f.Id < currentFrame).ToArray();
            // 在加入可能很老的任务起点前检索连续帧，避免把不同场景拼成一段运动。
            var comparison = Compare(frames, firstFrame, currentFrame, at);
            if (_taskFrame is { } source && source.Id < currentFrame && (frames.Length == 0 || source.Id < frames[0].Id))
                frames = [source, .. frames];
            var index = new HistoryIndex(Run, Range(_actions, item => item.Id), Range(_decisions, item => item.Id),
                new(notes.Count, notes.Count == 0 ? null : 1, notes.Count == 0 ? null : notes.Count),
                Range(frames, item => item.Id), new Dictionary<string, int>(_lastExecutedKeyFrame, StringComparer.Ordinal));
            return new View(this, index, notes, frames, comparison);
        }
    }

    /// <summary>从当前图向前取约一秒的连续片段，标明实际间隔，只汇总区间内完整执行的批次。</summary>
    private MotionComparison? Compare(HistoryFrame[] frames, int first, int current, double at)
    {
        if (first <= 0 || current <= first || !double.IsFinite(at)) return null;
        HistoryFrame? earlier = null;
        var newerAt = at;
        var newerId = current;
        for (var i = frames.Length - 1; i >= 0; i--)
        {
            var f = frames[i];
            if (f.Id < first || f.Id != newerId - 1 || !(newerAt - f.At is > 0 and <= 1)) break;
            if (earlier is not null && Math.Abs(at - f.At - 1) > Math.Abs(at - earlier.At - 1)) break;
            earlier = f;
            if (at - f.At >= 1) break;
            newerAt = f.At;
            newerId = f.Id;
        }
        if (earlier is null) return null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        long dx = 0, dy = 0, up = 0, down = 0;
        var count = 0;
        for (var i = _actions.Count - 1; i >= 0; i--)
        {
            var batch = _actions[i];
            if (batch.At < earlier.At) break;
            if (batch.End is not { } end || end > at || batch.Id < first || batch.Id >= current) continue;
            count++;
            foreach (var slice in batch.Slices)
            {
                dx += slice.Dx;
                dy += slice.Dy;
                if (slice.Wheel > 0) up += slice.Wheel;
                else down -= slice.Wheel;
                keys.UnionWith(slice.Keys);
            }
        }
        return new(earlier, Math.Round(at - earlier.At, 3), count, dx, dy, keys.ToArray(), up, down);
    }

    /// <summary>无需遍历整表即可取得可用范围。</summary>
    private static HistoryRange Range<T>(IReadOnlyList<T> values, Func<T, int> id) =>
        values.Count == 0 ? new(0, null, null) : new(values.Count, id(values[0]), id(values[^1]));

    /// <summary>每张新图对应一个视图，翻页期间新加入的事件不会导致页码偏移。</summary>
    private sealed class View(SessionHistory owner, HistoryIndex index, List<ProgressNote> notes,
        HistoryFrame[] frames, MotionComparison? comparison) : IAdvisorHistory
    {
        /// <inheritdoc />
        public MotionComparison? Comparison => comparison;

        /// <inheritdoc />
        public HistoryIndex Index => index;

        /// <summary>仅按需在助手线程整理变更。与原观察共用编号，同名任务跨局分别列出。</summary>
        private ObservationRecord[] TaskChanges()
        {
            var changes = new List<ObservationRecord>();
            string? run = null;
            var task = "";
            var prerequisite = "";
            for (var i = 0; i < index.Observations.Count; i++)
            {
                var note = notes[i];
                if (note.TaskUpdate is not { Task: not null } update || string.IsNullOrWhiteSpace(update.Reason))
                {
                    if (note.FocusUpdate is not null) changes.Add(new(i + 1, note));
                    continue;
                }
                if (note.Run != run)
                {
                    run = note.Run;
                    task = prerequisite = "";
                }
                var next = update.Task.Trim();
                var condition = next.Length == 0 ? "" : update.Prerequisite?.Trim() ?? prerequisite;
                if (next == task && condition == prerequisite && note.FocusUpdate is null) continue;
                task = next;
                prerequisite = condition;
                changes.Add(new(i + 1, note));
            }
            return changes.ToArray();
        }

        /// <summary>只在助手线程按需查同一目标的观察快照，沿用原编号，不查询引用过的网页或图片。</summary>
        private ObservationRecord[] MatchingNotes(string find, string? outcome)
        {
            bool Contains(string? value) => value?.Contains(find, StringComparison.OrdinalIgnoreCase) == true;
            var rows = new List<ObservationRecord>();
            for (var i = 0; i < index.Observations.Count; i++)
            {
                var note = notes[i];
                if (!string.IsNullOrEmpty(outcome) &&
                    !string.Equals(note.Outcome, outcome, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(find) &&
                    !Contains(note.Evidence) && !Contains(note.Attempt) && !Contains(note.Expected) &&
                    !Contains(note.Objective) && !Contains(note.Plan) && !Contains(note.GoalChange) &&
                    !Contains(note.TaskUpdate?.Task) && !Contains(note.TaskUpdate?.Reason) &&
                    !Contains(note.TaskUpdate?.Prerequisite) && !Contains(note.FocusUpdate?.Name) &&
                    !Contains(note.FocusUpdate?.Checkpoint) && !Contains(note.FocusUpdate?.Evidence) &&
                    !Contains(note.FocusUpdate?.FinishWhen)) continue;
                rows.Add(new(i + 1, note));
            }
            return rows.ToArray();
        }

        /// <summary>按起始批次分页。跨批次保留的键延续到最后一次实际执行的切片，松开后再按另计。</summary>
        private InteractionView[] KeyPresses(string key, int direction)
        {
            List<ExecutedBatch> actions;
            lock (owner._gate) actions = owner._actions.GetRange(0, index.Actions.Count);
            var presses = new List<InteractionView>();
            var retained = false;
            foreach (var batch in actions)
            {
                if (direction != 0)
                {
                    var clicks = batch.Slices.Sum(slice => Math.Max(0, direction * (long)slice.Wheel));
                    if (clicks > 0) presses.Add(new(batch.Id, key, batch.At, batch.End, null, null, clicks));
                    continue;
                }

                var down = retained && presses.Count > 0 && presses[^1].LastActionId == batch.Id - 1 &&
                    batch.At - presses[^1].FinishedAt is >= 0 and <= 1;
                var continued = 0;
                var started = 0;
                var pressed = false;
                foreach (var slice in batch.Slices)
                {
                    var held = slice.Keys.Contains(key, StringComparer.OrdinalIgnoreCase);
                    if (held && !down) pressed = true;
                    if (held && pressed) started++;
                    else if (held) continued++;
                    down = held;
                }
                // 同批先续按、再松开重按时，两段各自只计入对应的切片。
                if (continued > 0)
                {
                    var prior = presses[^1];
                    presses[^1] = prior with { LastActionId = batch.Id, FinishedAt = batch.End,
                        HeldSlices = prior.HeldSlices + continued };
                }
                if (pressed || (!down && batch.ExtensionMs > 0 &&
                    batch.ExtendedKeys?.Contains(key, StringComparer.OrdinalIgnoreCase) == true))
                    presses.Add(new(batch.Id, key, batch.At, batch.End, null, null,
                        LastActionId: batch.Id, HeldSlices: started));
                retained = batch.RetainedKeys?.Contains(key, StringComparer.OrdinalIgnoreCase) == true;
            }
            if (retained && presses.Count > 0 && presses[^1].LastActionId == actions[^1].Id)
                presses[^1] = presses[^1] with { FinishedAt = null };
            return presses.ToArray();
        }

        /// <summary>从本轮快照解出前后帧。原图已被淘汰、动作未结束或尚无连续后图时保留空值。</summary>
        private HistoryPage Interactions(InteractionView[] rows, double delay, int? next, int[] missing)
        {
            var pictures = new Dictionary<int, HistoryFrame>();
            var pairs = new List<InteractionView>();
            var positions = new Dictionary<int, int>();
            var ends = new int[frames.Length];
            // 用连续索引的终点约束二分查找，不能从旧任务起点跳到滚动缓存或跨过接管暂停。
            for (var i = frames.Length - 1; i >= 0; i--)
            {
                positions[frames[i].Id] = i;
                ends[i] = i + 1 < frames.Length && frames[i + 1].Id == frames[i].Id + 1 &&
                    frames[i + 1].At - frames[i].At is > 0 and <= 1 ? ends[i + 1] : i;
            }
            foreach (var row in rows)
            {
                int? first = null, last = null;
                if (positions.TryGetValue(row.ActionId, out var start))
                {
                    first = row.ActionId;
                    pictures[row.ActionId] = frames[start];
                    if (row.FinishedAt is { } end && end >= row.StartedAt)
                    {
                        var lo = start + 1;
                        var hi = ends[start] + 1;
                        while (lo < hi)
                        {
                            var mid = lo + (hi - lo) / 2;
                            if (frames[mid].At < end + delay) lo = mid + 1;
                            else hi = mid;
                        }
                        if (lo <= ends[start])
                        {
                            last = frames[lo].Id;
                            pictures[frames[lo].Id] = frames[lo];
                        }
                    }
                }
                pairs.Add(row with { BeforeFrameId = first, AfterFrameId = last });
            }
            return new("interactions", next, missing, Frames: pictures.Values.ToArray(), Interactions: pairs.ToArray());
        }

        /// <inheritdoc />
        public HistoryPage Read(HistoryRead request)
        {
            var kind = request.Kind;
            var size = request.Count;
            if (size < 1 || request.Before is <= 0)
                throw new ArgumentException("Invalid range");
            if (!string.IsNullOrWhiteSpace(request.Find) || !string.IsNullOrWhiteSpace(request.Outcome))
            {
                if (kind != "observations") throw new ArgumentException("Filters require observations.");
                var matches = MatchingNotes(request.Find?.Trim() ?? "", request.Outcome?.Trim());
                return Page(matches.Length, i => matches[i], e => e.Id,
                    (rows, next, missing) => new(kind, next, missing, Observations: rows));
            }
            if (kind == "interactions")
            {
                var key = request.Key?.Trim();
                var delay = request.AfterSeconds ?? 0;
                if (string.IsNullOrEmpty(key) || !double.IsFinite(delay) || delay < 0)
                    throw new ArgumentException("Expected a key and a non-negative delay.");
                var direction = key.Equals(WheelUp, StringComparison.OrdinalIgnoreCase) ? 1 :
                    key.Equals(WheelDown, StringComparison.OrdinalIgnoreCase) ? -1 : 0;
                var events = KeyPresses(key, direction);
                return Page(events.Length, i => events[i], e => e.ActionId,
                    (rows, next, missing) => Interactions(rows, delay, next, missing));
            }
            if (kind == "task_changes")
            {
                var changes = TaskChanges();
                return Page(changes.Length, i => changes[i], e => e.Id,
                    (rows, next, missing) => new(kind, next, missing, Observations: rows));
            }
            lock (owner._gate)
            {
                return kind switch
                {
                    "actions" => Page(index.Actions.Count, i => owner._actions[i], e => e.Id,
                        (rows, next, missing) => new(kind, next, missing, Actions: rows)),
                    "decisions" => Page(index.Decisions.Count, i => owner._decisions[i], e => e.Id,
                        (rows, next, missing) => new(kind, next, missing, Decisions: rows)),
                    "observations" => Page(index.Observations.Count, i => new ObservationRecord(i + 1, notes[i]), e => e.Id,
                        (rows, next, missing) => new(kind, next, missing, Observations: rows)),
                    "frames" => Page(frames.Length, i => frames[i], e => e.Id,
                        (rows, next, missing) => new(kind, next, missing, Frames: rows)),
                    _ => throw new ArgumentException("Unknown history kind"),
                };
            }

            // 二分查找第一个大于等于指定编号的位置，支持稀疏的决策和动作序号。
            HistoryPage Page<T>(int count, Func<int, T> get, Func<T, int> id, Func<T[], int?, int[], HistoryPage> result)
            {
                int LowerBound(int target)
                {
                    int lo = 0, hi = count;
                    while (lo < hi)
                    {
                        var mid = lo + (hi - lo) / 2;
                        if (id(get(mid)) < target) lo = mid + 1;
                        else hi = mid;
                    }
                    return lo;
                }

                var rows = new List<T>();
                if (request.Ids is { Length: > 0 } ids)
                {
                    if (ids.Length > size || request.Before is not null) throw new ArgumentException("Invalid ids");
                    var missing = new List<int>();
                    foreach (var key in ids.Distinct().OrderDescending())
                    {
                        var i = LowerBound(key);
                        if (i < count && id(get(i)) == key) rows.Add(get(i));
                        else missing.Add(key);
                    }
                    return result(rows.ToArray(), null, missing.ToArray());
                }

                var pos = request.Before is { } before ? LowerBound(before) : count;
                while (pos > 0 && rows.Count < size) rows.Add(get(--pos));
                return result(rows.ToArray(), pos > 0 ? id(rows[^1]) : null, []);
            }
        }
    }
}
