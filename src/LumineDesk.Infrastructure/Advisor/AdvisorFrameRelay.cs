using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>助手独占的 SSH 会话。动作模型连接不经过本通道，关闭时随宿主释放。</summary>
internal sealed class AdvisorFrameRelay(Func<string, ProcessStartInfo> startInfo, string root, string baseUrl,
    string model, string? spatialRoot = null, string? spatialPython = null) : IDisposable
{
    /// <summary>保持单个请求及其回包成对，取消后不在旧连接上继续读取。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>宿主退出时取消排队及正在处理的请求。</summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>远端进程仅在首次需要时启动。</summary>
    private Process? _process;

    /// <summary>聊天请求和历史查询必须命中同一组配置，禁止把更换后的模型密钥发到旧通道。</summary>
    internal bool Matches(SupervisorSettings settings) => settings.Ready &&
        settings.BaseUrl.Trim().TrimEnd('/') == baseUrl && settings.Model.Trim() == model;

    /// <summary>已授权的帧按请求编号查找，无推理请求的暂停帧按局号和帧号查找。只返回摘要。</summary>
    internal async Task<IReadOnlyDictionary<int, object>> LocateAsync(Dictionary<Guid, int> map, Guid run,
        int[] frameIds, CancellationToken token)
    {
        var result = new Dictionary<int, object>();
        if (frameIds.Length == 0 || run == Guid.Empty) return result;
        var ids = map.Keys.Select(r => r.ToString("N")).ToArray();
        var paused = frameIds.Except(map.Values).ToArray();
        var request = JsonSerializer.SerializeToUtf8Bytes(new { locate = ids, run = run.ToString("N"), paused });
        var response = await ExchangeAsync(request, null, 0, null, token).ConfigureAwait(false);
        var found = response["found"]?.AsObject() ?? throw new InvalidDataException();
        foreach (var (id, frame) in map)
        {
            if (found[id.ToString("N")]?.GetValue<string>() is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit))
                result.Add(frame, new GameFrameImage(null, digest: digest));
        }
        foreach (var frame in paused)
        {
            var key = frame.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (response["paused"]?[key]?.GetValue<string>() is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit))
                result.Add(frame, new GameFrameImage(null, digest: digest));
        }
        return result;
    }

    /// <summary>只对有类型的游戏图使用引用，日志只包含数量、字节数和状态。</summary>
    internal async Task<string> ChatAsync(SupervisorSettings settings, object payload, Action<string, object> log,
        CancellationToken token, object? scope = null)
    {
        if (!Matches(settings)) throw new InvalidOperationException("Frame relay destination changed");
        token.ThrowIfCancellationRequested();
        var frames = new FrameReferenceWriter();
        var options = new JsonSerializerOptions(AdvisorTools.Json) { Converters = { frames } };
        var timeoutSeconds = AdvisorHttp.ChatTimeoutSeconds(settings);
        var spatial = settings.SpatialMemory && spatialRoot is not null && spatialPython is not null ? scope : null;
        var request = JsonSerializer.SerializeToUtf8Bytes(new { payload, apiKey = settings.ApiKey?.Trim(), timeoutSeconds, spatial }, options);
        if (frames.Latest is null) throw new InvalidDataException("Missing current frame");
        log("model_request", new { bytes = request.Length + 1, settings.UploadKibPerSecond, relay = true, timeoutSeconds });
        var result = await ExchangeAsync(request, frames.Latest, settings.UploadKibPerSecond, log, token, timeoutSeconds + 15)
            .ConfigureAwait(false);
        var status = result["status"]?.GetValue<int>() ?? throw new InvalidDataException();
        if (status is < 200 or >= 300)
            throw new HttpRequestException("Advisor gateway request failed", null, (HttpStatusCode)status);
        return result["body"]?.GetValue<string>() ?? throw new InvalidDataException();
    }

    /// <summary>从发布包读取受信任的固定程序；SSH 命令只含字节长度。</summary>
    internal static byte[] ProgramBytes()
    {
        using var file = typeof(AdvisorFrameRelay).Assembly.GetManifestResourceStream("LumineDesk.Advisor.frame_relay.py")
            ?? throw new InvalidDataException("Missing frame relay program");
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        return bytes.ToArray();
    }

    /// <summary>复用远端清单索引。仅在下一次请求建立新通道，不重放已发送的请求。</summary>
    private async Task<Process> ConnectAsync(CancellationToken token)
    {
        if (_process is { HasExited: false }) return _process;
        Disconnect();
        var code = ProgramBytes();
        var command = FormattableString.Invariant(
            $"python3 -I -u -B -c 'import sys;exec(sys.stdin.buffer.read({code.Length}))'");
        var process = _process = Process.Start(startInfo(command)) ?? throw new IOException("SSH did not start");
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        await process.StandardInput.BaseStream.WriteAsync(code, token).ConfigureAwait(false);
        var header = JsonSerializer.SerializeToUtf8Bytes(new { root, baseUrl, model, spatialRoot, spatialPython,
            spatialSource = spatialRoot is not null && spatialPython is not null ? SpatialProgram() : null });
        await WriteAsync(process, header, 0, token).ConfigureAwait(false);
        return process;
    }

    /// <summary>仅从发布包加载视觉检索程序，网络请求和工具入参不能提供代码。</summary>
    internal static string SpatialProgram()
    {
        using var stream = typeof(AdvisorFrameRelay).Assembly.GetManifestResourceStream("LumineDesk.Advisor.spatial_memory.py")
            ?? throw new InvalidDataException("Missing spatial memory program");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>SSH 管道使用单行 UTF-8，仍遵循用户设置的本机上传速率。</summary>
    private static async Task WriteAsync(Process process, byte[] bytes, int rate, CancellationToken token)
    {
        var stream = process.StandardInput.BaseStream;
        if (rate > 0)
        {
            using var paced = new PacedJsonContent(bytes, rate);
            await paced.CopyToAsync(stream, token).ConfigureAwait(false);
        }
        else await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.WriteAsync("\n"u8.ToArray(), token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    /// <summary>取消会终止本通道，避免挂起的管道读取阻塞后续观察。</summary>
    private async Task<JsonObject> ExchangeAsync(byte[] request, GameFrameImage? latest, int rate,
        Action<string, object>? log, CancellationToken token, int deadlineSeconds = 30)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(deadlineSeconds));
        var ct = deadline.Token;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var drained = false;
        try
        {
            var process = await ConnectAsync(ct).ConfigureAwait(false);
            using var registration = ct.Register(() => Stop(process));
            await WriteAsync(process, request, rate, ct).ConfigureAwait(false);
            var extra = 0;
            var assembled = false;
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false)
                    ?? throw new EndOfStreamException("Frame relay disconnected");
                var reply = JsonNode.Parse(line)?.AsObject() ?? throw new InvalidDataException();
                if (reply["error"] is not null)
                {
                    log?.Invoke("frame_relay_error", new { missingCurrent = reply["error"]!.ToString() == "missing_frame" });
                    throw new IOException("Frame relay unavailable");
                }
                if (!assembled && extra == 0 && reply["need"] is { } need)
                {
                    if (latest?.WaitingFrame is not { } jpeg || need.ToString() != latest.Digest)
                        throw new InvalidDataException("Unexpected frame request");
                    var waiting = JsonSerializer.SerializeToUtf8Bytes(new { jpeg });
                    extra = waiting.Length + 1;
                    await WriteAsync(process, waiting, rate, ct).ConfigureAwait(false);
                    continue;
                }
                if (latest is not null && !assembled && reply["assembled"] is { } size)
                {
                    assembled = true;
                    log?.Invoke("frame_relay", new { bytes = request.Length + 1 + extra, waitingBytes = extra,
                        keyframeId = reply["keyframeId"]?.GetValue<int>(), keySaved = reply["keySaved"]?.GetValue<bool>(),
                        maxEffort = reply["maxEffort"]?.GetValue<bool>(), spatial = reply["spatial"]?.DeepClone(),
                        gatewayBytes = size.GetValue<int>(), frames = reply["frames"]!.GetValue<int>(),
                        distinct = reply["distinct"]!.GetValue<int>(), missing = reply["missing"]!.GetValue<int>() });
                    if (reply["spatial"] is not null)
                    {
                        // 仅在收到完整组图回执后可单独取消网关请求。读取本轮最后一行期间仍独占通道。
                        registration.Dispose();
                        var pending = process.StandardOutput.ReadLineAsync();
                        try
                        {
                            return FinalReply(await pending.WaitAsync(ct).ConfigureAwait(false));
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested && !_shutdown.IsCancellationRequested)
                        {
                            using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
                            await WriteAsync(process, "{\"cancel\":true}"u8.ToArray(), 0, grace.Token).ConfigureAwait(false);
                            _ = FinalReply(await pending.WaitAsync(grace.Token).ConfigureAwait(false));
                            drained = true;
                            log?.Invoke("frame_relay_cancelled", new { keptWarm = true });
                            throw;
                        }
                    }
                    continue;
                }
                if (latest is null ? reply["found"] is null : !assembled || reply["status"] is null)
                    throw new InvalidDataException("Unexpected frame relay response");
                return reply;
            }
        }
        catch
        {
            if (!drained) Disconnect();
            ct.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            _gate.Release();
            if (_shutdown.IsCancellationRequested) Disconnect();
        }
    }

    /// <summary>只接受单次组图之后唯一的网关结果，其他消息要求重新建立通道。</summary>
    private static JsonObject FinalReply(string? line)
    {
        if (line is null) throw new EndOfStreamException("Frame relay disconnected");
        var reply = JsonNode.Parse(line)?.AsObject() ?? throw new InvalidDataException();
        return reply["status"] is not null ? reply : throw new InvalidDataException("Unexpected frame relay response");
    }

    /// <summary>只终止本客户端创建的 SSH 进程。</summary>
    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>释放掌握的管道句柄，远端从 EOF 退出。</summary>
    private void Disconnect()
    {
        var process = Interlocked.Exchange(ref _process, null);
        if (process is null) return;
        Stop(process);
        process.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _shutdown.Cancel();
        if (!_gate.Wait(0)) return;
        try { Disconnect(); }
        finally { _gate.Release(); }
    }
}
