using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;

namespace LumineDesk.Core.Agent;

/// <summary>
/// 单步推理（原版 <c>infer_action</c>）：编码当前帧、请求模型、解析回复，返回动作与日志记录。
/// 除停止外的所有错误都写入记录（附带空动作），由运行循环决定是否重试；只有调用方写日志。
/// </summary>
public sealed class InferenceStep
{
    /// <summary>模型服务。</summary>
    private readonly IModelServer _model;

    /// <summary>图像处理。</summary>
    private readonly IFrameEncoder _encoder;

    /// <summary>时钟。</summary>
    private readonly IClock _clock;

    /// <summary>模型输入的最大分辨率。</summary>
    private readonly FrameSize _frameSize;

    /// <summary>停止信号。</summary>
    private readonly StopSignal _stop;

    /// <summary>随会话释放的助手。推理线程不等待观察结果。</summary>
    private readonly SupervisorSession? _supervisor;

    /// <summary>让输入线程逐片拦下接管之前已经排队的实时动作。</summary>
    internal bool AdvisorControlsInput => _supervisor?.ControlsInput == true;

    /// <summary>让执行线程在最后一刻复核操作授权。</summary>
    internal bool StepActive(string id) => _supervisor?.StepActive(id) == true;

    /// <summary>创建推理器。</summary>
    public InferenceStep(IModelServer model, IFrameEncoder encoder, IClock clock, FrameSize frameSize, StopSignal stop,
        SupervisorSession? supervisor = null)
    {
        _model = model;
        _encoder = encoder;
        _clock = clock;
        _frameSize = frameSize;
        _stop = stop;
        _supervisor = supervisor;
    }

    /// <summary>
    /// 执行一步推理。帧的所有权转移给本方法，结束时释放。
    /// </summary>
    /// <param name="frame">当前帧。</param>
    /// <param name="instruction">任务指令，写入记录。</param>
    /// <param name="systemPrompt">完整的 system prompt。</param>
    /// <param name="observationIndex">观察序号。</param>
    /// <exception cref="OperationCanceledException">推理过程中触发停止。</exception>
    public async Task<InferenceResult> RunAsync(IFrameLease? frame, string instruction, string systemPrompt, int observationIndex)
    {
        var started = _clock.Now;
        var record = new JsonObject
        {
            ["observation_index"] = observationIndex,
            ["instruction"] = instruction,
            ["processed_frame"] = null,
            ["raw_output"] = null,
            ["request_started_at_unix"] = null,
            ["response_received_at_unix"] = null,
            ["inference_started_monotonic"] = started,
            ["inference_started_at_unix"] = _clock.UnixNow,
        };

        var phase = "preprocess";
        var thought = string.Empty;
        IReadOnlyList<ActionSlice> action;
        string? rawOutput = null;
        AdvisorHint? hint = null;
        try
        {
            // 1. 缩放并编码当前帧。为控制执行记录体积，图片不写入记录（processed_frame 保持 null，与原版不同），只记尺寸和耗时。
            byte[]? jpeg = null;
            SupervisorWorker.StepBatch? step = null;
            if (frame is not null)
            {
                var encoded = _encoder.Encode(frame, _frameSize);
                hint = _supervisor?.Observe(frame, _encoder, encoded.Jpeg, observationIndex);
                if (hint is null) step = _supervisor?.TakeStep(frame, _encoder, observationIndex);
                frame.Dispose();
                frame = null;
                jpeg = encoded.Jpeg;
                record["processed_frame_width"] = encoded.Width;
                record["processed_frame_height"] = encoded.Height;
                record["frame_resize_ms"] = encoded.ResizeMs;
                record["frame_encode_ms"] = encoded.EncodeMs;
            }

            // 等待期间仍完成本帧采集与观察。沿用中性批次释放按键，不向模型发送伪造的决策历史。
            if (hint is null && (step is not null || AdvisorControlsInput || _supervisor?.WaitRemainingSeconds > 0))
            {
                var idle = step?.Actions ?? ActionProtocol.EmptyBatch();
                record["inference_finished_monotonic"] = _clock.Now;
                record["inference_finished_at_unix"] = _clock.UnixNow;
                record["inference_status"] = step is null ? "advisor_wait" : "advisor_step";
                if (step is not null) record["advisor_step_id"] = step.Id;
                if (step?.Pointer is { } point)
                {
                    record["advisor_point_x"] = point.Dx;
                    record["advisor_point_y"] = point.Dy;
                    record["advisor_pointer_op"] = point.Op;
                }
                record["advisor_wait_remaining_seconds"] = _supervisor?.WaitRemainingSeconds;
                record["action_string"] = ActionSlice.ToJson(idle);
                record["thought"] = "";
                record["reasoning_emitted"] = false;
                return new("", idle, record);
            }

            // 2. 请求模型。无论成败都在本线程记录收到响应的时刻和传输耗时。
            phase = "request";
            record["request_started_at_unix"] = _clock.UnixNow;
            record["request_started_monotonic"] = _clock.Now;
            ModelReply reply;
            try
            {
                reply = await _model.CompleteAsync(new ModelRequest(systemPrompt, jpeg, observationIndex, hint), _stop.Token)
                    .ConfigureAwait(false);
                if (hint is not null)
                {
                    _supervisor?.Acknowledge(hint, true);
                    record["advisor_hint_sent"] = true;
                    if (hint.TurnId is not null) record["advisor_turn_id"] = hint.TurnId;
                    record["advisor_replan_requested"] = hint.Replan;
                    hint = null;
                }
            }
            finally
            {
                record["response_received_at_unix"] = _clock.UnixNow;
                record["response_received_monotonic"] = _clock.Now;
                if (_model.LastRequestTiming is { } transport)
                {
                    record["transport_timing"] = transport.DeepClone();
                    foreach (var key in new[] { "request_started_at_unix", "response_received_at_unix",
                                 "request_started_monotonic", "response_received_monotonic" })
                    {
                        if (transport[key] is JsonValue value && RecordFields.AsDouble(value) is { } number)
                        {
                            record[key] = number;
                        }
                    }
                }
            }

            rawOutput = reply.Content;
            record["raw_output"] = rawOutput;

            // 3. 记录服务端实际使用的思考历史（不含图片）。
            phase = "history";
            record["mode"] = _model.Mode?.ToProtocolName();
            if (reply.ReasoningContext is { } context)
            {
                record["system_message"] = new JsonObject { ["role"] = "system", ["content"] = systemPrompt };
                var summary = new JsonObject();
                foreach (var (key, value) in context)
                {
                    if (key != "history")
                    {
                        summary[key] = value?.DeepClone();
                    }
                }

                record["reasoning_context"] = summary;
                var history = new JsonArray();
                foreach (var pair in context["history"]!.AsArray())
                {
                    history.Add(HistoryResult(pair!.AsArray()));
                }

                record["reasoning_history"] = history;
            }

            if (reply.Usage is { } usage)
            {
                record["server_usage"] = usage.DeepClone();
            }

            // 4. 解析动作。
            phase = "parse";
            var parsed = ActionProtocol.Parse(rawOutput);
            thought = parsed.Thought;
            action = parsed.Actions;
        }
        catch (OperationCanceledException) when (_stop.IsSet)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (hint is not null) _supervisor?.Acknowledge(hint, false);
            thought = string.Empty;
            action = ActionProtocol.EmptyBatch();
            record["error"] = exception.Message;
            record["error_phase"] = phase;
            record["fallback"] = "empty_action";
            ErrorDetails.Classify(exception, phase).WriteTo(record);
        }
        finally
        {
            frame?.Dispose();
        }

        var finished = _clock.Now;
        record["inference_finished_monotonic"] = finished;
        record["inference_finished_at_unix"] = _clock.UnixNow;
        var latencyStart = record.GetDouble("request_started_monotonic") ?? started;
        var latencyEnd = record.GetDouble("response_received_monotonic") ?? finished;

        // 带思考标记的回复即使解析后思考为空，也算一次思考回合。
        var emitted = thought.Length > 0 || (rawOutput is not null && ActionProtocol.HasThoughtMarker(rawOutput));
        record["thought"] = thought;
        record["action_string"] = ActionSlice.ToJson(action);
        record["inference_status"] = record.ContainsKey("error") ? "error" : "completed";
        record["inference_latency_ms"] = (latencyEnd - latencyStart) * 1000;
        record["reasoning_emitted"] = emitted;
        record["reasoning_received_at_unix"] = emitted ? record["response_received_at_unix"]?.DeepClone() : null;
        return new InferenceResult(thought, action, record);
    }

    /// <summary>
    /// 生成一条中断请求的记录，不借用更早请求的耗时（原版 <c>cancelled_record</c>）。
    /// </summary>
    /// <param name="model">模型服务。</param>
    /// <param name="clock">时钟。</param>
    /// <param name="observationIndex">观察序号。</param>
    /// <param name="metadata">观察元数据。</param>
    /// <param name="cancelled">推理是否在开始前就被取消。</param>
    public static JsonObject CancelledRecord(IModelServer model, IClock clock, int observationIndex, JsonObject metadata,
        bool cancelled)
    {
        var record = (JsonObject)metadata.DeepClone();
        var transport = model.LastRequestTiming;
        if (!cancelled && transport is not null
                       && (transport.GetDouble("request_started_at_unix") ?? double.NegativeInfinity)
                       >= (metadata.GetDouble("request_queued_at_unix") ?? double.PositiveInfinity))
        {
            record.Merge(transport);
        }

        record["observation_index"] = observationIndex;
        record["action_status"] = "cancelled";
        record["inference_status"] = "cancelled";
        record["processed_frame"] = null;
        record["raw_output"] = null;
        record["thought"] = string.Empty;
        record["action_string"] = new JsonArray();
        record["reasoning_emitted"] = false;
        record["reasoning_received_at_unix"] = null;
        record["inference_finished_at_unix"] = clock.UnixNow;
        record["error"] = "Stopped before an inference result was collected";
        return record;
    }

    /// <summary>
    /// 整理一轮服务端历史，保留服务端实际使用的回复（原版 <c>_history_result</c>）。
    /// 原版在没有观察序号时会从图片地址取出 base64 图片写入 processed_frame，这里为控制体积不保存图片。
    /// </summary>
    private static JsonObject HistoryResult(JsonArray pair)
    {
        var user = pair[0]!.AsObject();
        var assistant = pair[1]!.AsObject();
        var content = user["content"]!.AsArray();
        var userText = string.Join("\n", content
            .Select(part => part!.AsObject())
            .Where(part => part.GetString("type") == "text")
            .Select(part => part.GetString("text") ?? string.Empty));
        var rawOutput = assistant.GetString("content") ?? string.Empty;

        JsonNode thought;
        JsonNode action;
        try
        {
            var parsed = ActionProtocol.Parse(rawOutput);
            thought = parsed.Thought;
            action = ActionSlice.ToJson(parsed.Actions);
        }
        catch (Exception)
        {
            thought = string.Empty;
            action = rawOutput;
        }

        return new JsonObject
        {
            ["observation_index"] = user["observation_index"]?.DeepClone(),
            ["user_text"] = userText,
            ["raw_output"] = rawOutput,
            ["thought"] = thought,
            ["action_string"] = action,
        };
    }
}
