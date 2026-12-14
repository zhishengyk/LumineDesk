using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>助手独占的 SSH 会话。动作模型连接不经过本通道，关闭时随宿主释放。</summary>
internal sealed class AdvisorFrameRelay(Func<string, ProcessStartInfo> startInfo, string root, string baseUrl,
    string model) : IDisposable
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

    /// <summary>按请求编号验证帧，仅取摘要。真实路径、原始图片和模型认证均不参与这次往返。</summary>
    internal async Task<IReadOnlyDictionary<int, object>> LocateAsync(Dictionary<Guid, int> map, CancellationToken token)
    {
        var result = new Dictionary<int, object>();
        if (map.Count == 0) return result;
        var ids = map.Keys.Select(r => r.ToString("N")).ToArray();
        var request = JsonSerializer.SerializeToUtf8Bytes(new { locate = ids });
        var response = await ExchangeAsync(request, null, 0, null, token).ConfigureAwait(false);
        var found = response["found"]?.AsObject() ?? throw new InvalidDataException();
        foreach (var (id, frame) in map)
        {
            if (found[id.ToString("N")]?.GetValue<string>() is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit))
                result.Add(frame, new GameFrameImage(null, digest: digest));
        }
        return result;
    }

    /// <summary>只对有类型的游戏图使用引用，日志只包含数量、字节数和状态。</summary>
    internal async Task<string> ChatAsync(SupervisorSettings settings, object payload, Action<string, object> log,
        CancellationToken token)
    {
        if (!Matches(settings)) throw new InvalidOperationException("Frame relay destination changed");
        token.ThrowIfCancellationRequested();
        var frames = new FrameReferenceWriter();
        var options = new JsonSerializerOptions(AdvisorTools.Json) { Converters = { frames } };
        var request = JsonSerializer.SerializeToUtf8Bytes(new { payload, apiKey = settings.ApiKey?.Trim() }, options);
        if (frames.Latest is null) throw new InvalidDataException("Missing current frame");
        log("model_request", new { bytes = request.Length + 1, settings.UploadKibPerSecond, relay = true });
        var result = await ExchangeAsync(request, frames.Latest, settings.UploadKibPerSecond, log, token)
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
        var header = JsonSerializer.SerializeToUtf8Bytes(new { root, baseUrl, model });
        await WriteAsync(process, header, 0, token).ConfigureAwait(false);
        return process;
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
        Action<string, object>? log, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(latest is null ? 30 : 115));
        var ct = deadline.Token;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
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
                        gatewayBytes = size.GetValue<int>(), frames = reply["frames"]!.GetValue<int>(),
                        distinct = reply["distinct"]!.GetValue<int>(), missing = reply["missing"]!.GetValue<int>() });
                    continue;
                }
                if (latest is null ? reply["found"] is null : !assembled || reply["status"] is null)
                    throw new InvalidDataException("Unexpected frame relay response");
                return reply;
            }
        }
        catch
        {
            Disconnect();
            ct.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            _gate.Release();
            if (_shutdown.IsCancellationRequested) Disconnect();
        }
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
