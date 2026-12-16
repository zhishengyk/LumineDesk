using System.Globalization;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;
using LumineDesk.Core.Telemetry;
using Microsoft.Extensions.Logging;
using LumineDesk.Core.Application;

namespace LumineDesk.Core.Agent;

/// <summary>
/// 实时运行循环（原版 <c>run.py</c> 的 <c>run_loop</c> 与 <c>_execute_batch</c>，逐段移植）。
/// <para>
/// 三个槽位：pending（推理中的请求）、queued（已返回、等待执行的动作）、executing（动作线程正在执行的批次）。
/// 回复早到时等当前批次执行完；回复晚到时立即结束空等。两种情况都在两个工作者都空闲的那一刻采样新帧。
/// </para>
/// <para>本方法运行在协调线程上，并独占循环状态；动作批次在专用动作线程上执行。</para>
/// </summary>
public sealed class AgentLoop
{
    /// <summary>循环参数。</summary>
    private readonly AgentLoopOptions _options;

    /// <summary>游戏控制器。</summary>
    private readonly GameController _game;

    /// <summary>模型服务。</summary>
    private readonly IModelServer _model;

    /// <summary>单步推理。</summary>
    private readonly InferenceStep _inference;

    /// <summary>执行日志。</summary>
    private readonly IRunLog _log;

    /// <summary>人手接管信号。</summary>
    private readonly IUserTakeoverSignal _takeover;

    /// <summary>时钟。</summary>
    private readonly IClock _clock;

    /// <summary>状态通知。</summary>
    private readonly IAgentMonitor _monitor;

    /// <summary>日志。</summary>
    private readonly ILogger _logger;

    /// <summary>创建运行循环。</summary>
    public AgentLoop(AgentLoopOptions options, GameController game, IModelServer model, InferenceStep inference,
        IRunLog log, IUserTakeoverSignal takeover, IClock clock, IAgentMonitor monitor, ILogger logger)
    {
        _options = options;
        _game = game;
        _model = model;
        _inference = inference;
        _log = log;
        _takeover = takeover;
        _clock = clock;
        _monitor = monitor;
        _logger = logger;
    }

    /// <summary>停止信号。</summary>
    private StopSignal Stop => _game.Stop;

    /// <summary>
    /// 运行直到停止、达到最大步数或出现不可恢复的错误。调用前模型服务应已 reset（原版启动时的 reset 去重）。
    /// </summary>
    /// <exception cref="OperationCanceledException">操作者停止。</exception>
    /// <exception cref="InvalidOperationException">不可恢复的错误。</exception>
    public void Run()
    {
        var instruction = _options.Instruction;
        var continuity = _options.Continuity.Mode == ContinuityMode.Adaptive
            ? new ActionContinuity(_options.Continuity, _options.ActionProfile, _clock)
            : null;
        var latency = continuity is null ? null : new LatencyEstimate();
        var requestedAt = 0.0;

        using var actionWorker = new SingleThreadWorker("lumine-action", ThreadPriority.AboveNormal);
        PendingInference? pending = null;
        Task? executing = null;
        (IReadOnlyList<ActionSlice> Action, JsonObject Record)? queued = null;
        JsonObject? activeRecord = null;
        var activeTiming = new JsonObject();
        var records = new Queue<JsonObject>();
        var observations = new Dictionary<int, JsonObject>();
        var requests = 0;
        // 无输入等待继续产生观察编号，独立于实时模型实际请求的额度。
        var observationsCount = 0;
        var invalidActions = 0;
        JsonObject? recoveryRecord = null;
        var retry = new RetryBackoff(_clock);
        var started = _clock.Now;

        // 按观察顺序提交记录（包括在前一批动作完成之前收到的推理错误），供历史和视频读取方使用。
        void FlushRecords()
        {
            while (records.Count > 0 && records.Peek().GetString("action_status") is not ("queued" or "executing"))
            {
                if (records.Peek().GetString("context_recovery_status") is "pending" or "retrying")
                {
                    break;
                }

                var record = records.Dequeue();
                var observationIndex = record.GetInt("observation_index")!.Value;
                int? actionIndex = record.ContainsKey("action_started_elapsed_ms") ? observationIndex : null;
                // 先通知界面再交给写入线程，之后写入线程独占该记录。
                _monitor.OnRecord(record);
                _log.Submit(record, observationIndex + 1, actionIndex);
            }
        }

        PendingInference SubmitObservation()
        {
            Stop.ThrowIfSet();
            var (frame, metadata) = _game.Observe();
            if (continuity is not null)
            {
                requestedAt = _clock.Now;
            }

            var observation = metadata.ToJson();
            observation["request_queued_at_unix"] = _clock.UnixNow;
            observation["instruction"] = instruction;
            var index = observationsCount++;
            observations[index] = observation;
            var currentInstruction = instruction;
            requests++;
            return new PendingInference(index,
                () => _inference.RunAsync(frame, currentInstruction, _options.SystemPrompt, index));
        }

        void CollectAction()
        {
            var record = activeRecord!;
            try
            {
                executing!.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                record["action_status"] = "interrupted";
                record["action_error"] = $"{exception.GetType().Name}: {exception.Message}";
                throw;
            }
            finally
            {
                record.Merge(activeTiming);
                if (activeTiming.GetDouble("action_started_monotonic") is { } actionStarted)
                {
                    record["action_started_elapsed_ms"] = (actionStarted - started) * 1000;
                }

                if (activeTiming.GetDouble("action_slices_finished_monotonic") is { } slicesFinished)
                {
                    record["action_slices_finished_elapsed_ms"] = (slicesFinished - started) * 1000;
                }

                if (activeTiming.GetDouble("action_finished_monotonic") is { } actionFinished)
                {
                    record["action_finished_elapsed_ms"] = (actionFinished - started) * 1000;
                }
            }

            if (record.GetBool("advisor_step_cancelled") || record.GetBool("advisor_interrupted_lumine"))
            {
                record["action_status"] = "interrupted";
                return;
            }
            record["action_status"] = "executed";
            record["action_completed_at_unix"] = activeTiming["action_finished_at_unix"]?.DeepClone();
            record["action_completed_elapsed_ms"] = record["action_finished_elapsed_ms"]?.DeepClone();
        }

        InferenceResult CollectResponse(PendingInference inference)
        {
            var result = inference.Task.GetAwaiter().GetResult();
            var record = result.Record;
            var receivedAt = record.GetDouble("response_received_monotonic")
                             ?? record.GetDouble("inference_finished_monotonic")!.Value;
            if (observations.Remove(record.GetInt("observation_index")!.Value, out var metadata))
            {
                record.Merge(metadata);
            }

            if (record.GetString("inference_status") is "advisor_wait" or "advisor_step")
            {
                requests--;
            }
            else if (latency is not null && result.Action.Count > 0 && !result.HasError)
            {
                latency.Observe((record.GetDouble("inference_latency_ms") ?? 0.0) / 1000,
                    record.GetBool("reasoning_emitted"));
            }

            record["response_elapsed_ms"] = (receivedAt - started) * 1000;
            record["action_status"] = result.HasError ? "inference_error" : "empty_action";
            records.Enqueue(record);
            return result;
        }

        try
        {
            _game.Reset();
            _monitor.OnStatus(new AgentStatus(AgentState.Running));
            var mousePaused = false;
            // 是否已向界面报告退避状态；下一次成功时恢复为运行中。
            var backoffReported = false;
            pending = SubmitObservation();
            while (true)
            {
                Stop.ThrowIfSet();
                _log.Check();

                // 人手接管：放弃排队和已返回的动作，松开输入，直到用户停止操作一段时间。
                if (_takeover.IsPaused)
                {
                    if (!mousePaused)
                    {
                        mousePaused = true;
                        var pauseMs = (int)Math.Round(_takeover.PauseSeconds * 1000);
                        _logger.LogInformation("[Paused: user mouse takeover ({PauseMs}ms idle wait)] Releasing inputs until clear...", pauseMs);
                        _monitor.OnStatus(new AgentStatus(AgentState.UserTakeover, "User mouse takeover"));
                        _game.SetCursorClip(false);
                    }

                    if (executing is not null)
                    {
                        Task.WaitAny([executing], 300);
                        if (executing.IsCompleted)
                        {
                            CollectAction();
                            executing = null;
                            activeRecord = null;
                        }
                    }

                    if (executing is null)
                    {
                        _game.ExecuteNoOp();
                    }

                    if (queued is { } discardedAction)
                    {
                        discardedAction.Record["action_status"] = "discarded";
                        queued = null;
                    }

                    if (pending is not null && pending.Task.IsCompleted)
                    {
                        CollectResponse(pending).Record["action_status"] = "discarded";
                        pending = null;
                    }

                    FlushRecords();
                    StopWait(0.02);
                    continue;
                }

                if (mousePaused)
                {
                    mousePaused = false;
                    _logger.LogInformation("[Resumed] User mouse idle; resuming control.");
                    _game.SetCursorClip(true);
                    _monitor.OnStatus(new AgentStatus(AgentState.Running));
                }

                if (executing is not null && executing.IsCompleted)
                {
                    CollectAction();
                    executing = null;
                    activeRecord = null;
                }

                if (pending is not null && pending.Task.IsCompleted)
                {
                    var result = CollectResponse(pending);
                    var record = result.Record;
                    pending = null;
                    // 失败的请求不能插入一批定时的空动作。
                    if (!result.HasError && result.Action.Count > 0)
                    {
                        invalidActions = 0;
                        retry.Reset();
                        record["action_status"] = "queued";
                        queued = (result.Action, record);
                        if (backoffReported)
                        {
                            backoffReported = false;
                            _monitor.OnStatus(new AgentStatus(AgentState.Running));
                        }
                    }
                    else
                    {
                        var invalidOutput = !result.HasError
                                            || (record.GetString("error_phase") == "parse" && record.GetBool("retryable"));
                        var error = record.GetString("error") ?? "Model returned no action frames";
                        // 可恢复的错误一直重试直到停止；永久性错误立即结束。
                        if (!record.GetBool("retryable", defaultValue: true))
                        {
                            // 类别按状态码和错误类型确定，消息与原版相同。
                            throw new SessionFailureException(
                                SessionFailureClassifier.Classify(record.GetInt("http_status"), record.GetString("error_type")),
                                $"Inference stopped for a non-retryable error: {error}");
                        }

                        if (invalidOutput)
                        {
                            invalidActions++;
                            record["consecutive_invalid_actions"] = invalidActions;
                            if (invalidActions >= AgentLoopOptions.InvalidActionResetThreshold)
                            {
                                recoveryRecord = record;
                                record["context_recovery_status"] = "pending";
                                record["context_recovery_attempts"] = new JsonArray();
                            }
                        }

                        record["retry_delay_seconds"] = retry.Defer();
                        var failureKind = invalidOutput ? "invalid model action" : "inference request failed";
                        _logger.LogWarning("Observation {Index}: {Kind}; discarding and retrying in {Delay}s: {Error}",
                            record.GetInt("observation_index"), failureKind, FormatSeconds(retry.Delay), error);
                        _monitor.OnStatus(new AgentStatus(AgentState.RetryBackoff, error, retry.Deadline));
                        backoffReported = true;
                    }
                }

                if (pending is null && executing is null)
                {
                    if ((_options.MaxSteps == 0 || requests < _options.MaxSteps) && retry.Remaining() == 0)
                    {
                        if (recoveryRecord is not null)
                        {
                            // 两个工作者都空闲，不会有请求或动作与服务端重置竞争；重置完成后才截取新帧。
                            _game.ExecuteNoOp();
                            var attempt = new JsonObject { ["started_at_unix"] = _clock.UnixNow };
                            recoveryRecord["context_recovery_attempts"]!.AsArray().Add(attempt);
                            _logger.LogWarning("Repeated invalid actions; clearing model history and KV cache.");
                            _monitor.OnStatus(new AgentStatus(AgentState.ContextReset, "Clearing model history and KV cache"));
                            var recovering = recoveryRecord;
                            var resetSucceeded = false;
                            try
                            {
                                _model.ResetAsync(Stop.Token).GetAwaiter().GetResult();
                                resetSucceeded = true;
                            }
                            catch (OperationCanceledException) when (Stop.IsSet)
                            {
                                throw;
                            }
                            catch (Exception exception)
                            {
                                var details = ErrorDetails.Classify(exception, "request");
                                attempt["error"] = exception.Message;
                                details.WriteTo(attempt);
                                recovering["context_recovery_status"] = details.Retryable ? "retrying" : "failed";
                                if (!details.Retryable)
                                {
                                    throw;
                                }

                                retry.Defer();
                                _logger.LogWarning("Model context reset failed; retrying in {Delay}s: {Error}",
                                    FormatSeconds(retry.Delay), exception.Message);
                                _monitor.OnStatus(new AgentStatus(AgentState.RetryBackoff, exception.Message, retry.Deadline));
                                backoffReported = true;
                            }
                            finally
                            {
                                attempt["finished_at_unix"] = _clock.UnixNow;
                            }

                            if (resetSucceeded)
                            {
                                recovering["context_recovery_status"] = "completed";
                                recoveryRecord = null;
                                invalidActions = 0;
                                instruction = _options.Instruction;
                                retry.Reset();
                                _logger.LogInformation("Model context reset; capturing a new frame and continuing.");
                                _monitor.OnStatus(new AgentStatus(AgentState.Running));
                                backoffReported = false;
                            }
                        }

                        if (recoveryRecord is null)
                        {
                            pending = SubmitObservation();
                        }
                    }
                }

                if (executing is null && queued is { } next)
                {
                    queued = null;
                    activeRecord = next.Record;
                    Stop.ThrowIfSet();
                    activeTiming = new JsonObject();
                    var timing = activeTiming;
                    var successor = pending;
                    var nextRequestedAt = latency is null ? 0.0 : requestedAt;
                    var predictedLatency = latency?.Seconds ?? 0.0;
                    var stepId = activeRecord.GetString("advisor_step_id");
                    var pointX = activeRecord.GetInt("advisor_point_x");
                    var pointY = activeRecord.GetInt("advisor_point_y");
                    var pointerOp = activeRecord.GetString("advisor_pointer_op");
                    var live = activeRecord.GetString("inference_status") != "advisor_wait" && stepId is null;
                    executing = actionWorker.Submit(() =>
                    {
                        if (stepId is not null && (!_inference.StepActive(stepId) ||
                            pointX is int x && pointY is int y && !_game.PreparePointer(x, y, pointerOp)))
                        {
                            timing["advisor_step_cancelled"] = true;
                            _game.ExecuteNoOp();
                            return;
                        }
                        ExecuteBatch(next.Action, timing, successor, live ? continuity : null, nextRequestedAt, predictedLatency, stepId, live);
                    });
                    activeRecord["action_status"] = "executing";
                    _monitor.OnActionStarted(activeRecord.GetInt("observation_index")!.Value, next.Action);
                }

                FlushRecords();
                if (pending is not null || executing is not null)
                {
                    // 任务完成会立即唤醒；超时只用于在两个工作者都忙时检查停止。
                    var tasks = new List<Task>(2);
                    if (pending is not null)
                    {
                        tasks.Add(pending.Task);
                    }

                    if (executing is not null)
                    {
                        tasks.Add(executing);
                    }

                    Task.WaitAny(tasks.ToArray(), 20);
                }
                else if (_options.MaxSteps > 0 && requests >= _options.MaxSteps)
                {
                    break;
                }
                else
                {
                    // 只有连续的推理失败会走到这里退避；正常的晚到回复会立即交接。
                    StopWait(Math.Min(0.02, retry.Remaining()));
                }
            }
        }
        finally
        {
            if (recoveryRecord is not null
                && recoveryRecord.GetString("context_recovery_status") is "pending" or "retrying")
            {
                recoveryRecord["context_recovery_status"] = "cancelled";
            }

            // 两个工作者共享停止信号。动作线程还可能按键时，协调线程绝不松键。
            Stop.Set();
            actionWorker.Shutdown();
            if (activeRecord is not null && activeRecord.GetString("action_status") == "executing")
            {
                // 停止可能与一批刚好执行完的动作竞争；在动作线程结束后读取真实结果，而不是猜测。
                try
                {
                    CollectAction();
                }
                catch (Exception)
                {
                    // 状态和错误已写入记录；保留原始的退出原因。
                }
            }

            try
            {
                _game.ExecuteNoOp();
            }
            finally
            {
                if (pending is not null)
                {
                    try
                    {
                        pending.Task.Wait();
                    }
                    catch (Exception)
                    {
                        // 停止中断了请求，下面记录为 cancelled。
                    }
                }

                if (pending is not null && pending.Task.IsCompletedSuccessfully)
                {
                    // 保留已经返回的晚到回复，但不执行它。
                    var result = CollectResponse(pending);
                    if (result.Action.Count > 0 && !result.HasError)
                    {
                        result.Record["action_status"] = "discarded";
                    }
                }
                else if (pending is not null)
                {
                    // 被中断的 HTTP 等待仍是一个已请求的步骤：保留它的序号和已知时刻，不编造回复。
                    var index = observationsCount - 1;
                    observations.Remove(index, out var metadata);
                    records.Enqueue(InferenceStep.CancelledRecord(_model, _clock, index, metadata ?? new JsonObject(),
                        cancelled: !pending.Started));
                }

                foreach (var record in records)
                {
                    if (record.GetString("action_status") == "queued")
                    {
                        record["action_status"] = "discarded";
                    }
                }

                FlushRecords();
            }
        }
    }

    /// <summary>
    /// 在动作线程上执行一批动作，并记录时间（原版 <c>_execute_batch</c>）。
    /// </summary>
    /// <param name="action">动作批次。</param>
    /// <param name="timing">本批次的时间记录，执行完后由协调线程合并进步骤记录。</param>
    /// <param name="nextResponse">下一批的推理（执行开始时已提交的请求）。</param>
    /// <param name="continuity">自适应交接器，默认模式为 null。</param>
    /// <param name="nextRequestedAt">下一批请求的发出时刻。</param>
    /// <param name="predictedLatency">预测的推理延迟（秒）。</param>
    private void ExecuteBatch(IReadOnlyList<ActionSlice> action, JsonObject timing, PendingInference? nextResponse,
        ActionContinuity? continuity, double nextRequestedAt, double predictedLatency, string? stepId, bool live)
    {
        bool SuccessorReady()
        {
            _game.CheckRealtimeInput();
            // 下一批还在推理时，配置的松开键（移动键）在批次边界松开；
            // 其他按住的输入可以跨过短暂的推理延迟，但不重放鼠标移动或动作。
            if (nextResponse is not null && !nextResponse.Task.IsCompleted)
            {
                _game.ReleaseKeys(_game.ActiveKeys.Where(key => _options.HandoffReleaseKeys.Contains(key)));
                if (_game.ActiveKeys.Count > 0)
                {
                    var graceStarted = _clock.Now;
                    var deadline = graceStarted + AgentLoopOptions.InputHandoffGraceSeconds;
                    try
                    {
                        while (!nextResponse.Task.IsCompleted)
                        {
                            _game.CheckRealtimeInput();
                            var remaining = deadline - _clock.Now;
                            if (remaining <= 0)
                            {
                                return false;
                            }

                            nextResponse.WaitFor(Math.Min(0.005, remaining));
                        }

                        _game.CheckRealtimeInput();
                    }
                    finally
                    {
                        timing["action_input_grace_ms"] = (_clock.Now - graceStarted) * 1000;
                    }
                }
            }

            // 在动作边界检查不可变的推理结果；仅已提交的请求（或失败、空的回复）不能保持按键。
            if (nextResponse is null || !nextResponse.Task.IsCompletedSuccessfully)
            {
                return false;
            }

            var next = nextResponse.Task.Result;
            return next.Action.Count > 0 && !next.HasError && !Stop.IsSet;
        }

        double? batchFinishedAt = null;

        void BatchCompleted()
        {
            batchFinishedAt = _clock.Now;
            var finished = _clock.Now;
            var durationMs = (finished - timing.GetDouble("action_started_monotonic")!.Value) * 1000;
            timing["action_slices_finished_at_unix"] = _clock.UnixNow;
            timing["action_slices_finished_monotonic"] = finished;
            timing["action_slices_duration_ms"] = durationMs;
            timing["action_overrun_ms"] = Math.Max(0.0, durationMs - timing.GetDouble("action_target_duration_ms")!.Value);
        }

        Func<bool> handoff = () => !_inference.AdvisorControlsInput && SuccessorReady();
        Action<ActionSlice>? onSlice = null;
        if (continuity is not null)
        {
            var focus = _game.ContinuityFocus();
            var observation = _game.ContinuityObservation(continuity.Settings.VisualFeedback);
            var executed = new JsonArray();
            var trace = new JsonObject
            {
                ["model_frames"] = ActionSlice.ToJson(action),
                ["executed_frames"] = executed,
                ["extension"] = null,
                ["predicted_latency_ms"] = predictedLatency * 1000,
                ["next_request_monotonic"] = nextResponse is not null ? nextRequestedAt : null,
                ["observation_monotonic"] = observation?.CapturedAt,
                ["reason"] = "action_interrupted",
            };
            timing["action_continuity"] = trace;
            onSlice = slice => executed.Add(slice.ToJson());
            handoff = () => !_inference.AdvisorControlsInput && continuity.Handoff(_game, action, nextResponse, nextRequestedAt, predictedLatency,
                focus, observation, trace, batchFinishedAt);
        }

        timing["action_started_at_unix"] = _clock.UnixNow;
        timing["action_started_monotonic"] = _clock.Now;
        timing["action_target_duration_ms"] = action.Count * _game.ActionDuration * 1000;
        try
        {
            // 逐片复核助手权限。取消只结束本批，主动停止和焦点检查仍走原路径。
            // 接管前已发出的模型请求可能晚于 begin 返回，禁止它继续按键或延长上一批动作。
            Func<bool>? continueInput = live ? () =>
            {
                if (!_inference.AdvisorControlsInput) return true;
                timing["advisor_interrupted_lumine"] = true;
                return false;
            } : null;
            if (stepId is not null)
            {
                var completed = 0;
                onSlice = _ => completed++;
                continueInput = () =>
                {
                    if (_inference.StepActive(stepId)) return true;
                    timing["advisor_step_cancelled"] = true;
                    timing["advisor_executed_slices"] = completed;
                    return false;
                };
            }
            // 保留原始输出，只有拦截发生时才为回执补充实际切片。助手的指针步骤不能虚报成功。
            if (_game.HasClickGuard)
            {
                var report = onSlice;
                var index = 0;
                ActionSlice[]? filtered = null;
                onSlice = actual =>
                {
                    if (!ReferenceEquals(action[index], actual))
                    {
                        filtered ??= action.ToArray();
                        filtered[index] = actual;
                        if (stepId is not null) timing["advisor_step_cancelled"] = true;
                    }
                    index++;
                    report?.Invoke(actual);
                };
                _game.Step(action, handoff, onSlice, BatchCompleted, continueInput);
                if (filtered is not null) timing["click_guard_frames"] = ActionSlice.ToJson(filtered[..index]);
            }
            else _game.Step(action, handoff, onSlice, BatchCompleted, continueInput);
            // Step 已在 finally 中执行保留或释放。只记录仍按住的模型键，不改变交接行为。
            var retained = new JsonArray();
            foreach (var key in _game.ActiveKeys) retained.Add(key);
            timing["action_retained_keys"] = retained;
        }
        finally
        {
            timing["action_finished_at_unix"] = _clock.UnixNow;
            timing["action_finished_monotonic"] = _clock.Now;
        }
    }

    /// <summary>协调线程的可中断等待，停止时抛出异常。</summary>
    private void StopWait(double seconds)
    {
        if (Stop.Wait(seconds))
        {
            Stop.ThrowIfSet();
        }
    }

    /// <summary>按 Python <c>{:g}</c> 的风格格式化秒数。</summary>
    private static string FormatSeconds(double seconds) => seconds.ToString("0.###", CultureInfo.InvariantCulture);
}
