using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Agent;
using LumineDesk.Core.Ports;
using Microsoft.Extensions.Logging;
using LumineDesk.Core.Application;

namespace LumineDesk.Infrastructure.Logging;

/// <summary>
/// 有界的后台 JSONL 日志（原版 <c>StepLogger</c>）。协调线程和动作线程不做任何文件 IO。
/// 队列满或写入失败时停止运行，而不是悄悄丢失记录或让截图积压。
/// </summary>
public sealed class JsonlRunLog : IRunLog
{
    /// <summary>队列容量，与原版相同。</summary>
    public const int Capacity = 64;

    /// <summary>关闭时等待写完的超时。</summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 序列化选项：不转义中文，允许 NaN 等特殊浮点值。必须指定 TypeInfoResolver，
    /// 否则写出 <c>JsonValue.Create(byte[])</c> 保存的 processed_frame 时会抛出异常。
    /// </summary>
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        TypeInfoResolver = RunLogJsonContext.Default,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>JSON 写入选项。</summary>
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        SkipValidation = true,
    };

    /// <summary>待写入的记录。</summary>
    private readonly BlockingCollection<(JsonObject Record, int Step, int? ActionIndex, bool IsEvent)> _queue = new(Capacity);

    /// <summary>日志文件路径。</summary>
    private readonly string _path;

    /// <summary>当前主日志，由日志线程在完整记录之间切换。</summary>
    private FileStream _stream;

    /// <summary>工厂为本次运行分配的保留策略。直接追加现有日志时不管理同目录文件。</summary>
    private readonly RunLogRetention? _retention;

    /// <summary>写入线程。</summary>
    private readonly Thread _thread;

    /// <summary>日志。</summary>
    private readonly ILogger _logger;

    /// <summary>可选的本地请求编号索引。只在日志线程上更新。</summary>
    private readonly IFrameArchive? _archive;

    /// <summary>事件文件，只在写入线程上使用。</summary>
    private FileStream? _eventStream;

    /// <summary>写入线程的错误。</summary>
    private volatile Exception? _error;

    /// <summary>是否已关闭。</summary>
    private bool _closed;

    /// <summary>以追加方式打开日志文件并启动写入线程。</summary>
    public JsonlRunLog(string path, ILogger logger, IFrameArchive? archive = null)
        : this(path, logger, archive, null) { }

    /// <summary>新运行创建独立主文件，首次清理时将新运行计入保留次数。</summary>
    internal JsonlRunLog(string path, ILogger logger, IFrameArchive? archive, RunLogRetention? retention)
    {
        _path = path;
        _logger = logger;
        _archive = archive;
        _retention = retention;
        _stream = retention is null
            ? new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 1 << 16)
            : RunLogRetention.OpenMain(path);
        _retention?.Prune();
        _thread = new Thread(Write) { Name = "lumine-log", IsBackground = true, Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <inheritdoc />
    public void Submit(JsonObject record, int step, int? actionObservationIndex)
    {
        Check();
        if (_queue.IsAddingCompleted)
        {
            throw new InvalidOperationException("Execution log writer is closed");
        }

        if (!_queue.TryAdd((record, step, actionObservationIndex, false)))
        {
            throw new SessionFailureException(SessionFailureKind.LogWriter, "Execution log queue is full; stopping before records are lost");
        }
    }

    /// <inheritdoc />
    public void Check()
    {
        if (_error is { } error)
        {
            throw new InvalidOperationException($"Execution log writer failed: {error.Message}", error);
        }
    }

    /// <inheritdoc />
    public void WriteServerConfig(JsonObject record)
    {
        var line = record.ToJsonString(SerializerOptions) + "\n";
        File.AppendAllText(_path + ".server.jsonl", line);
        _retention?.Invalidate();
    }

    /// <inheritdoc />
    public void WriteEvent(JsonObject record)
    {
        if (_queue.IsAddingCompleted || !_queue.TryAdd((record, 0, null, true)))
        {
            _logger.LogWarning("Execution log queue is full or closed; run event dropped: {Event}", record.GetString("event"));
        }
    }

    /// <inheritdoc />
    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _queue.CompleteAdding();
        var finished = _thread.Join(CloseTimeout);
        _stream.Dispose();
        if (finished)
        {
            _eventStream?.Dispose();
        }
        if (!finished)
        {
            throw new InvalidOperationException("Execution log writer did not finish within the shutdown timeout");
        }

        Check();
    }

    /// <summary>写入线程主循环。</summary>
    private void Write()
    {
        try
        {
            using var writer = new Utf8JsonWriter(_stream, WriterOptions);
            foreach (var (record, step, actionIndex, isEvent) in _queue.GetConsumingEnumerable())
            {
                if (isEvent)
                {
                    WriteEventLine(record);
                    continue;
                }

                if (_retention is not null)
                    _stream = _retention.RotateIfFull(_stream);
                writer.Reset(_stream);
                record.Remove("advisor_run_id", out var run);
                var row = RecordFormatter.Format(record, step, actionIndex);
                row.WriteTo(writer, SerializerOptions);
                writer.Flush();
                _stream.WriteByte((byte)'\n');
                _stream.Flush();
                _retention?.Account(writer.BytesCommitted + 1);
                LogStep(row);
                if (_archive is not null && Guid.TryParseExact(run?.ToString(), "N", out var runId))
                {
                    try
                    {
                        if (Guid.TryParseExact(row["transport_timing"]?["request_id"]?.ToString(), "N", out var request))
                            _archive.Index(runId, step, request);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("Frame index unavailable for step {Step} ({Reason})", step, ex.GetType().Name);
                    }
                }
            }
            _retention?.Prune();
        }
        catch (Exception exception)
        {
            _error = exception;
        }
    }

    /// <summary>在写入线程上把一条事件追加到 <c>&lt;log&gt;.events.jsonl</c>；文件在第一条事件时创建。</summary>
    private void WriteEventLine(JsonObject record)
    {
        _eventStream ??= new FileStream(_path + ".events.jsonl", FileMode.Append, FileAccess.Write, FileShare.Read);
        var bytes = System.Text.Encoding.UTF8.GetBytes(record.ToJsonString(SerializerOptions) + "\n");
        _eventStream.Write(bytes);
        _eventStream.Flush();
        _retention?.Account(bytes.Length);
    }

    /// <summary>每步的简要日志（原版的控制台输出），只在 Debug 级别输出。</summary>
    private void LogStep(JsonObject row)
    {
        if (!_logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        _logger.LogDebug("[{WallTime}] Step: {Step}, reasoning={Reasoning}, status={Status}, Thought: {Thought}, Action: {Action}{Error}",
            row.GetString("wall_time"), row.GetInt("step"), row.GetBool("reasoning_emitted"),
            row.GetString("action_status") ?? row.GetString("inference_status") ?? "recorded",
            row.GetString("thought"), row["action_string"]?.ToJsonString(),
            row.GetString("error") is { } error ? ", Error: " + error : string.Empty);
    }
}
