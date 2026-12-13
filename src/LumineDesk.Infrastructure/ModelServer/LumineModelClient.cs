using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using Microsoft.Extensions.Logging;

namespace LumineDesk.Infrastructure.ModelServer;

/// <summary>
/// 已在运行的 Lumine 模型服务的 OpenAI 兼容客户端（原版 <c>ModelClient</c>）。
/// 不管理服务生命周期；采样参数由服务端配置，客户端不发送。同一时刻最多一个请求。
/// </summary>
public sealed class LumineModelClient : IModelServerConnection
{
    /// <summary>reset 请求的超时（秒），与原版相同。</summary>
    private const double ResetTimeoutSeconds = 10;

    /// <summary>图片 data URL 前缀。</summary>
    private static readonly byte[] DataUrlPrefix = "\"data:image/jpeg;base64,"u8.ToArray();

    /// <summary>JSON 写入选项：不转义中文和 base64 字符，与原版 orjson 输出一致。</summary>
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>HTTP 客户端，禁止自动重定向。</summary>
    private readonly HttpClient _http;

    /// <summary>模型名。</summary>
    private readonly string _modelName;

    /// <summary>API Key。</summary>
    private readonly string? _apiKey;

    /// <summary>单次回复的 token 上限。</summary>
    private readonly int _maxTokens;

    /// <summary>请求超时。</summary>
    private readonly TimeSpan _timeout;

    /// <summary>复用的请求体缓冲区（请求串行发送）。</summary>
    private readonly ArrayBufferWriter<byte> _payload = new(256 * 1024);

    /// <summary>最近一次请求的耗时快照。</summary>
    private JsonObject? _lastRequestTiming;

    /// <summary>创建客户端。</summary>
    /// <param name="settings">连接设置。</param>
    /// <param name="logger">日志。</param>
    /// <param name="handler">HTTP 处理器，测试时注入；为 null 时使用禁止重定向、不走代理的默认处理器。</param>
    /// <exception cref="ArgumentException">服务地址不合法。</exception>
    public LumineModelClient(ModelServerSettings settings, ILogger logger, HttpMessageHandler? handler = null)
    {
        ApiUrl = ModelEndpoint.Normalize(settings.ApiUrl);
        _modelName = settings.ModelName;
        _apiKey = string.IsNullOrEmpty(settings.ApiKey) ? null : settings.ApiKey;
        _maxTokens = settings.MaxTokens;
        _timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
        if (_apiKey is not null && ApiUrl.StartsWith("http://", StringComparison.Ordinal)
                                && !ModelEndpoint.IsLoopback(ModelEndpoint.HostOf(ApiUrl)))
        {
            logger.LogWarning("MODEL_API_KEY will be sent over unencrypted HTTP to a non-loopback host. Use HTTPS to protect it.");
        }

        handler ??= new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <inheritdoc />
    public string ApiUrl { get; }

    /// <inheritdoc />
    public ModelMode? Mode { get; private set; }

    /// <inheritdoc />
    public JsonObject? LastRequestTiming => Volatile.Read(ref _lastRequestTiming);

    /// <inheritdoc />
    public async Task<ServerConfig> CheckServerConfigAsync(CancellationToken cancellationToken)
    {
        var healthUrl = ModelEndpoint.ServiceRoute(ApiUrl, "/health");
        JsonObject health;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, healthUrl);
            AddAuthorization(request);
            using var response = await SendAsync(request, _timeout, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            EnsureSuccess(response, body);
            health = JsonNode.Parse(body) as JsonObject
                     ?? throw new ModelServerException("Server /health must return a JSON object", false, "RuntimeError");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ModelServerException exception) when (exception.ErrorType == "RuntimeError")
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ModelServerException($"Cannot read model server configuration at {healthUrl}: {exception.Message}",
                false, exception.GetType().Name, inner: exception);
        }

        if (health["reasoning"] is not JsonValue reasoningValue
            || reasoningValue.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Fatal("Server /health must expose a boolean \"reasoning\" (start the server with --reasoning or --no-reasoning)");
        }

        var reasoning = reasoningValue.GetValueKind() == JsonValueKind.True;
        var mode = reasoning ? ModelMode.Reasoning : ModelMode.Instant;
        var required = new List<string> { "reasoning", "force_thinking_steps", "action_window_frames", "max_len" };
        if (reasoning)
        {
            required.Add("reasoning_history_rounds");
        }

        var missing = required.Where(key => !health.ContainsKey(key)).ToList();
        if (missing.Count > 0)
        {
            throw Fatal($"Server /health must expose {string.Join(", ", missing)} in {mode.ToProtocolName()} mode");
        }

        var config = new JsonObject();
        foreach (var key in required)
        {
            config[key] = health[key]?.DeepClone();
        }

        if (!TryGetInteger(config["force_thinking_steps"], out var forceThinkingSteps))
        {
            throw Fatal("Server /health must expose integer force_thinking_steps");
        }

        int? historyRounds = null;
        if (reasoning)
        {
            if (!TryGetInteger(config["reasoning_history_rounds"], out var rounds) || rounds < 0)
            {
                throw Fatal("Server /health must expose reasoning_history_rounds >= 0");
            }

            historyRounds = rounds;
        }

        var samplingKeys = reasoning
            ? new[] { "reasoning_temperature", "reasoning_top_p", "action_temperature", "action_top_p" }
            : new[] { "action_temperature", "action_top_p" };
        foreach (var key in samplingKeys)
        {
            if (health.ContainsKey(key))
            {
                config[key] = health[key]?.DeepClone();
            }
        }

        foreach (var flag in new[] { "advisor_replan_v1", "advisor_text_v1" })
        {
            if (reasoning && health[flag]?.GetValueKind() == JsonValueKind.True)
            {
                config[flag] = true;
            }
        }

        Mode = mode;
        return new ServerConfig(mode, forceThinkingSteps, config["action_window_frames"]?.DeepClone(),
            config["max_len"]?.DeepClone(), historyRounds, config);
    }

    /// <inheritdoc />
    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _lastRequestTiming, null);
        var resetUrl = ModelEndpoint.ServiceRoute(ApiUrl, "/reset");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, resetUrl);
            AddAuthorization(request);
            using var response = await SendAsync(request, TimeSpan.FromSeconds(ResetTimeoutSeconds), cancellationToken)
                .ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            EnsureSuccess(response, body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ModelServerException exception)
        {
            throw new ModelServerException($"Server reset failed: {exception.Message}", exception.Retryable,
                exception.ErrorType, exception.HttpStatus, inner: exception);
        }
    }

    /// <inheritdoc />
    public async Task<ModelReply> CompleteAsync(ModelRequest request, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _lastRequestTiming, null);
        var reasoning = Mode == ModelMode.Reasoning;

        // 1. 序列化请求体：图片 base64 直接写入请求缓冲区，不经过中间字符串。
        var encodeStarted = Stopwatch.GetTimestamp();
        WritePayload(request, reasoning);
        var encodeMs = Stopwatch.GetElapsedTime(encodeStarted).TotalMilliseconds;
        var requestId = Guid.NewGuid().ToString("N");
        var timing = new JsonObject
        {
            ["request_id"] = requestId,
            ["request_bytes"] = _payload.WrittenCount,
            ["request_json_encode_ms"] = encodeMs,
            ["request_started_at_unix"] = UnixNow(),
            ["request_started_monotonic"] = MonotonicNow(),
        };
        Publish(timing);

        // 2. 发送请求；无论成败都记录收到响应的时刻。
        HttpResponseMessage response;
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, ApiUrl)
            {
                Content = new ReadOnlyMemoryContent(_payload.WrittenMemory),
            };
            message.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
            AddAuthorization(message);
            message.Headers.TryAddWithoutValidation("X-Evaluation-Request-Id", requestId);
            try
            {
                response = await SendAsync(message, _timeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                timing["response_received_at_unix"] = UnixNow();
                timing["response_received_monotonic"] = MonotonicNow();
                Publish(timing);
            }
        }
        catch (ModelServerException exception)
        {
            throw WithTiming(exception, timing);
        }

        JsonObject body;
        using (response)
        {
            byte[] content;
            try
            {
                content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new ModelServerException($"Model API request failed: {exception.Message}", true,
                    exception.GetType().Name, timing: Snapshot(timing), inner: exception);
            }

            try
            {
                EnsureSuccess(response, content);
            }
            catch (ModelServerException exception)
            {
                throw WithTiming(exception, timing);
            }

            timing["response_bytes"] = content.Length;
            if (response.Headers.TryGetValues("X-Evaluation-Timing", out var values))
            {
                // 诊断头不能影响推理。
                try
                {
                    if (JsonNode.Parse(string.Join(",", values)) is JsonObject serverTiming)
                    {
                        timing["server_timing"] = serverTiming;
                    }
                }
                catch (JsonException)
                {
                }
            }

            // 3. 解析响应体。JSON 损坏属于可重试的传输错误。
            var decodeStarted = Stopwatch.GetTimestamp();
            try
            {
                body = JsonNode.Parse(content) as JsonObject
                       ?? throw new JsonException("Response body is not a JSON object");
            }
            catch (JsonException exception)
            {
                throw new ModelServerException(exception.Message, true, "JSONDecodeError", timing: Snapshot(timing),
                    inner: exception);
            }

            timing["response_json_decode_ms"] = Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds;
            Publish(timing);
        }

        // 4. 取出回复文本和服务端统计。
        var choice = body["choices"] is JsonArray { Count: > 0 } choices ? choices[0] as JsonObject : null;
        var contentNode = (choice?["message"] as JsonObject)?["content"];
        if (choice is null || choice["message"] is not JsonObject messageObject || !messageObject.ContainsKey("content"))
        {
            var text = body.ToJsonString();
            throw Fatal($"Unexpected API response: {text[..Math.Min(500, text.Length)]}", timing);
        }

        var reply = contentNode switch
        {
            JsonArray parts => string.Concat(parts.OfType<JsonObject>().Select(part =>
                part["text"] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : string.Empty)),
            JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(reply))
        {
            throw Fatal("Model API returned an empty message", timing);
        }

        var usage = new JsonObject();
        foreach (var key in new[] { "usage", "_latency_ms", "_gpu_wall_ms" })
        {
            if (body[key] is { } node)
            {
                usage[key] = node.DeepClone();
            }
        }

        if (choice["finish_reason"] is { } finishReason)
        {
            usage["finish_reason"] = finishReason.DeepClone();
        }

        if (!reasoning)
        {
            // Instant 模式：服务端维护滑动窗口，客户端无需跟踪。
            return new ModelReply(reply, Snapshot(timing), null, usage);
        }

        // reasoning 模式：服务端返回本次实际使用的稀疏思考前缀（图片已替换为 image_ref 占位）。
        if (body["reasoning_context"] is not JsonObject context || context["history"] is not JsonArray)
        {
            throw Fatal("Server must return reasoning_context.history in reasoning mode", timing);
        }

        return new ModelReply(reply, Snapshot(timing), (JsonObject)context.DeepClone(), usage);
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    /// <summary>
    /// 写入请求体，字段顺序与原版相同：model、messages、max_tokens、stream，
    /// 再按模式加 include_reasoning_context 或 action_only。
    /// </summary>
    private void WritePayload(ModelRequest request, bool reasoning)
    {
        _payload.ResetWrittenCount();
        using var writer = new Utf8JsonWriter(_payload, WriterOptions);
        writer.WriteStartObject();
        writer.WriteString("model", _modelName);
        writer.WriteStartArray("messages");

        writer.WriteStartObject();
        writer.WriteString("role", "system");
        writer.WriteString("content", request.SystemPrompt);
        writer.WriteEndObject();

        writer.WriteStartObject();
        writer.WriteString("role", "user");
        writer.WriteStartArray("content");
        if (request.Jpeg is { } jpeg)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "image_url");
            writer.WritePropertyName("image_url");
            WriteDataUrl(writer, jpeg);
            writer.WriteEndObject();
            if (reasoning && request.Hint is { } hint)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "text");
                writer.WriteString("text", hint.Text);
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
        if (reasoning)
        {
            // 服务端把该字段保存在历史中，便于把思考历史与本地保存的帧对应。
            writer.WriteNumber("observation_index", request.ObservationIndex);
        }

        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteNumber("max_tokens", _maxTokens);
        writer.WriteBoolean("stream", false);
        if (reasoning)
        {
            writer.WriteBoolean("include_reasoning_context", true);
            if (request.Jpeg is not null && request.Hint is { Replan: true })
            {
                writer.WriteBoolean("advisor_replan", true);
            }
        }
        else
        {
            // Instant 模式：服务端强制 <|action_start|> 并屏蔽思考标记，回复只有动作。
            writer.WriteBoolean("action_only", true);
        }

        writer.WriteEndObject();
        writer.Flush();
    }

    /// <summary>把 "data:image/jpeg;base64,..." 作为 JSON 字符串直接写出。</summary>
    private static void WriteDataUrl(Utf8JsonWriter writer, byte[] jpeg)
    {
        var length = DataUrlPrefix.Length + Base64.GetMaxEncodedToUtf8Length(jpeg.Length) + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            DataUrlPrefix.CopyTo(buffer, 0);
            Base64.EncodeToUtf8(jpeg, buffer.AsSpan(DataUrlPrefix.Length), out _, out var written);
            var end = DataUrlPrefix.Length + written;
            buffer[end] = (byte)'"';
            writer.WriteRawValue(buffer.AsSpan(0, end + 1), skipInputValidation: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 发送请求，超时和传输错误转为可重试的 <see cref="ModelServerException"/>；调用方取消时抛出取消异常。
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutSource.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw new ModelServerException($"Model API request failed: timed out after {timeout.TotalSeconds:g}s", true,
                "Timeout", inner: exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw new ModelServerException($"Model API request failed: {exception.Message}", true,
                exception.GetType().Name, inner: exception);
        }
        catch (Exception exception) when (exception is InvalidOperationException or UriFormatException)
        {
            throw new ModelServerException($"Model API request failed: {exception.Message}", false,
                exception.GetType().Name, inner: exception);
        }
    }

    /// <summary>
    /// 检查状态码（原版 <c>raise_for_status</c> 与重定向检查）：
    /// 408 / 429 / 5xx 以及 409 "slot is busy" 可重试，3xx 和其他 4xx 不可重试。
    /// </summary>
    private static void EnsureSuccess(HttpResponseMessage response, byte[] body)
    {
        var status = (int)response.StatusCode;
        if (status is >= 200 and < 300)
        {
            return;
        }

        if (status is >= 300 and < 400)
        {
            throw new ModelServerException(
                $"Model API returned HTTP {status}. Redirects are disabled. Use the final endpoint URL.",
                false, "HTTPError", status);
        }

        var text = Encoding.UTF8.GetString(body);
        var busy = status == (int)HttpStatusCode.Conflict && text.Contains("slot is busy", StringComparison.OrdinalIgnoreCase);
        var retryable = status is 408 or 429 or >= 500 and < 600 || busy;
        throw new ModelServerException($"Model API HTTP {status}: {text[..Math.Min(500, text.Length)]}", retryable,
            "HTTPError", status);
    }

    /// <summary>添加 Bearer Token。</summary>
    private void AddAuthorization(HttpRequestMessage request)
    {
        if (_apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_apiKey}");
        }
    }

    /// <summary>发布不可变的耗时快照，停止时读取方不会与修改竞争。</summary>
    private void Publish(JsonObject timing) => Volatile.Write(ref _lastRequestTiming, Snapshot(timing));

    /// <summary>复制耗时记录。</summary>
    private static JsonObject Snapshot(JsonObject timing) => (JsonObject)timing.DeepClone();

    /// <summary>不可重试的错误。</summary>
    private static ModelServerException Fatal(string message, JsonObject? timing = null) =>
        new(message, false, "RuntimeError", timing: timing is null ? null : Snapshot(timing));

    /// <summary>给异常附上耗时记录。</summary>
    private static ModelServerException WithTiming(ModelServerException exception, JsonObject timing) =>
        new(exception.Message, exception.Retryable, exception.ErrorType, exception.HttpStatus, Snapshot(timing),
            exception.InnerException ?? exception);

    /// <summary>是否为 JSON 整数（排除布尔值）。</summary>
    private static bool TryGetInteger(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue json || json.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        if (json.TryGetValue(out value))
        {
            return true;
        }

        return json.TryGetValue<JsonElement>(out var element) && element.TryGetInt32(out value);
    }

    /// <summary>当前 Unix 时间（秒）。</summary>
    private static double UnixNow() => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

    /// <summary>当前单调时间（秒），与 Core 的 SystemClock 一致。</summary>
    private static double MonotonicNow() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
}
