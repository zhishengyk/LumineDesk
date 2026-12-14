using System.Text.Json.Nodes;
using LumineDesk.Infrastructure.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LumineDesk.Infrastructure.Tests.Logging;

/// <summary>JSONL 执行日志。</summary>
public sealed class JsonlRunLogTests : IDisposable
{
    /// <summary>临时目录。</summary>
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lumine-tests-" + Guid.NewGuid().ToString("N"));

    /// <summary>去掉单调时间字段，补充步号、时区，并为 *_at_unix 生成 *_at 本地时间字符串；timestamp 优先取收到响应的时刻。</summary>
    [Fact]
    public void Format_MatchesOriginalFields()
    {
        var record = new JsonObject
        {
            ["request_started_monotonic"] = 1.0,
            ["request_started_at_unix"] = 1_700_000_000.5,
            ["response_received_at_unix"] = 1_700_000_001.25,
            ["inference_finished_at_unix"] = 1_700_000_002.0,
            ["reasoning_received_at_unix"] = null,
        };
        var row = RecordFormatter.Format(record, 3, null);
        Assert.False(row.ContainsKey("request_started_monotonic"));
        Assert.Equal(3, row["step"]!.GetValue<int>());
        Assert.True(row.ContainsKey("executed_action_observation_index"));
        Assert.Null(row["executed_action_observation_index"]);
        Assert.Matches(@"^[+-]\d\d:\d\d$", row["log_timezone"]!.GetValue<string>());
        Assert.Equal(RecordFormatter.WallTime(1_700_000_000.5), row["request_started_at"]!.GetValue<string>());
        Assert.True(row.ContainsKey("reasoning_received_at"));
        Assert.Null(row["reasoning_received_at"]);
        Assert.Equal(1_700_000_001.25, row["timestamp"]!.GetValue<double>());
        Assert.EndsWith(".250" + row["log_timezone"]!.GetValue<string>(), row["wall_time"]!.GetValue<string>());
    }

    /// <summary>时间字符串格式与 Python isoformat(timespec="milliseconds") 相同。</summary>
    [Fact]
    public void WallTime_UsesIsoFormatWithOffset()
    {
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}[+-]\d\d:\d\d$", RecordFormatter.WallTime(1_700_000_000.123)!);
        Assert.Null(RecordFormatter.WallTime(null));
    }

    /// <summary>运行事件写入 .events.jsonl，主日志只有步骤记录；关闭后提交的事件被丢弃。</summary>
    [Fact]
    public void Events_GoToSidecarFile()
    {
        var factory = new RunLogFactory(NullLoggerFactory.Instance);
        var log = factory.Create(_directory, 0, 0, out var path);
        log.Submit(new JsonObject { ["observation_index"] = 0 }, 1, null);
        log.WriteEvent(new JsonObject { ["event"] = "focus_lost", ["duration_ms"] = 1500.0 });
        log.Submit(new JsonObject { ["observation_index"] = 1 }, 2, null);
        log.Close();
        log.WriteEvent(new JsonObject { ["event"] = "after_close" });

        // 主日志只有步骤记录，事件按顺序写入 .events.jsonl。
        Assert.Equal(2, File.ReadAllLines(path).Length);
        var events = File.ReadAllLines(path + ".events.jsonl");
        var line = Assert.Single(events);
        Assert.Equal("focus_lost", JsonNode.Parse(line)!["event"]!.GetValue<string>());
    }

    /// <summary>记录中的字节值写出为 base64（InferenceStep 现在不再写入图片，写入器仍支持字节值）。</summary>
    [Fact]
    public void Writes_ProcessedFrameBytesAsBase64()
    {
        var factory = new RunLogFactory(NullLoggerFactory.Instance);
        var log = factory.Create(_directory, 0, 0, out var path);
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xD9];
        log.Submit(new JsonObject { ["observation_index"] = 0, ["processed_frame"] = JsonValue.Create(jpeg) }, 1, null);
        log.Close();

        var row = JsonNode.Parse(Assert.Single(File.ReadAllLines(path)))!;
        Assert.Equal(Convert.ToBase64String(jpeg), row["processed_frame"]!.GetValue<string>());
    }

    /// <summary>按顺序写入一行一条记录，不转义中文；服务端配置写入单独的文件。</summary>
    [Fact]
    public void Writes_OneLinePerRecord()
    {
        var factory = new RunLogFactory(NullLoggerFactory.Instance);
        var log = factory.Create(_directory, 0, 0, out var path);
        Assert.Matches(@"general_game_async_\d{8}_\d{6}_\d{6}\.jsonl$", path);
        log.Submit(new JsonObject { ["observation_index"] = 0, ["thought"] = "向前走" }, 1, 0);
        log.Submit(new JsonObject { ["observation_index"] = 1, ["value"] = double.NaN }, 2, null);
        log.WriteServerConfig(new JsonObject { ["mode"] = "instant" });
        log.Close();
        log.Close();

        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"向前走\"", lines[0]);
        Assert.Equal(1, JsonNode.Parse(lines[0])!["step"]!.GetValue<int>());
        Assert.Contains("NaN", lines[1]);
        Assert.Equal("instant", JsonNode.Parse(File.ReadAllText(path + ".server.jsonl"))!["mode"]!.GetValue<string>());
        Assert.Throws<InvalidOperationException>(() => log.Submit(new JsonObject(), 3, null));
    }

    /// <summary>创建新日志前只保留最近的运行（含新日志），较早运行的主日志和旁路文件一并删除，其他文件不动。</summary>
    [Fact]
    public void Create_PrunesOldRuns()
    {
        Directory.CreateDirectory(_directory);
        string[] stamps = ["20260101_000000_000001", "20260101_000000_000002", "20260101_000000_000003"];
        foreach (var stamp in stamps)
        {
            var file = Path.Combine(_directory, $"general_game_async_{stamp}.jsonl");
            File.WriteAllText(file, "{}\n");
            File.WriteAllText(file + ".server.jsonl", "{}\n");
            File.WriteAllText(file + ".events.jsonl", "{}\n");
        }
        var other = Path.Combine(_directory, "notes.txt");
        File.WriteAllText(other, "keep");

        var factory = new RunLogFactory(NullLoggerFactory.Instance);
        var log = factory.Create(_directory, 2, 0, out var path);
        log.Close();

        // 保留最新的一次旧运行和新日志，其余旧运行连同旁路文件被删除。
        var runs = Directory.GetFiles(_directory, "general_game_async_*.jsonl")
            .Select(Path.GetFileName)
            .Where(name => !name!.EndsWith(".server.jsonl") && !name.EndsWith(".events.jsonl"))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal([$"general_game_async_{stamps[2]}.jsonl", Path.GetFileName(path)], runs);
        Assert.True(File.Exists(Path.Combine(_directory, $"general_game_async_{stamps[2]}.jsonl.events.jsonl")));
        Assert.False(File.Exists(Path.Combine(_directory, $"general_game_async_{stamps[0]}.jsonl.server.jsonl")));
        Assert.False(File.Exists(Path.Combine(_directory, $"general_game_async_{stamps[1]}.jsonl.events.jsonl")));
        Assert.True(File.Exists(other));
    }

    /// <summary>构造一份带固定时间戳的已结束日志，不分配大块内容。</summary>
    private string Previous(int number, long bytes)
    {
        Directory.CreateDirectory(_directory);
        var file = Path.Combine(_directory, $"general_game_async_20260101_000000_{number:D6}.jsonl");
        using var stream = File.Create(file);
        stream.SetLength(bytes);
        return file;
    }

    /// <summary>容量包含分段和旁路文件，恰好达到上限时不删除，下一行超限便清理整局。</summary>
    [Fact]
    public void Capacity_PrunesWhileRunningAndAccountsForAllFiles()
    {
        var oldest = Previous(1, 256 * 1024);
        var previous = Previous(2, 512 * 1024);
        File.WriteAllBytes(oldest + ".events.jsonl", new byte[64 * 1024]);
        File.WriteAllBytes(oldest + ".server.jsonl", new byte[64 * 1024]);
        File.WriteAllBytes(oldest + ".part00000001.jsonl", new byte[128 * 1024]);
        var log = new RunLogFactory(NullLoggerFactory.Instance).Create(_directory, 0, 1, out var path);
        try
        {
            Assert.True(File.Exists(oldest));
            log.Submit(new JsonObject { ["thought"] = "开始" }, 1, null);
            Assert.True(SpinWait.SpinUntil(() => !Directory.EnumerateFiles(_directory,
                Path.GetFileName(oldest) + "*").Any(), TimeSpan.FromSeconds(3)));
            Assert.True(File.Exists(previous));
            Assert.True(File.Exists(path));
            log.Check();
        }
        finally
        {
            log.Close();
        }
    }

    /// <summary>单局写满时只淘汰最早的封存分段。按段加主文件读取能得到连续、完整的尾部记录。</summary>
    [Fact]
    public void Capacity_LongSessionKeepsRecentWholeRowsAndSidecars()
    {
        var log = new RunLogFactory(NullLoggerFactory.Instance).Create(_directory, 1, 1, out var path);
        log.WriteServerConfig(new JsonObject { ["mode"] = "test" });
        log.WriteEvent(new JsonObject { ["event"] = "start" });
        var text = new string('a', 130 * 1024);
        for (var step = 1; step <= 20; step++)
            log.Submit(new JsonObject { ["thought"] = text }, step, null);
        log.Close();

        var parts = Directory.GetFiles(_directory, "*.part*.jsonl").Order(StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(parts);
        Assert.False(File.Exists(path + ".part00000001.jsonl"));
        Assert.True(File.Exists(path + ".server.jsonl"));
        Assert.True(File.Exists(path + ".events.jsonl"));
        Assert.InRange(new DirectoryInfo(_directory).GetFiles().Sum(f => f.Length), 1, 1 << 20);
        var steps = parts.Append(path).SelectMany(File.ReadLines)
            .Select(line => JsonNode.Parse(line)!["step"]!.GetValue<int>()).ToArray();
        Assert.InRange(steps.Length, 3, 7);
        Assert.Equal(Enumerable.Range(21 - steps.Length, steps.Length), steps);
        Assert.Equal(20, JsonNode.Parse(File.ReadLines(path).Last())!["step"]!.GetValue<int>());
    }

    /// <summary>关闭体积限制后即使单局持续增长也不分段，次数限制照常生效。</summary>
    [Fact]
    public void Capacity_DisabledDoesNotSplitOrRemoveOversizedRun()
    {
        var oldest = Previous(1, 2 << 20);
        var previous = Previous(2, 2 << 20);
        var log = new RunLogFactory(NullLoggerFactory.Instance).Create(_directory, 2, 0, out var path);
        for (var step = 1; step <= 3; step++)
            log.Submit(new JsonObject { ["thought"] = new string('x', 512 * 1024) }, step, null);
        log.Close();
        Assert.False(File.Exists(oldest));
        Assert.True(File.Exists(previous));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.part*.jsonl"));
        Assert.Equal(3, File.ReadLines(path).Count());
    }

    /// <summary>另一个运行仍在写入时，保护它的主文件、事件文件和已完成分段。</summary>
    [Fact]
    public void Capacity_ProtectsOpenWriterAndItsSidecars()
    {
        var factory = new RunLogFactory(NullLoggerFactory.Instance);
        var other = factory.Create(_directory, 0, 0, out var path);
        try
        {
            File.WriteAllBytes(path + ".part00000001.jsonl", new byte[1 << 20]);
            File.WriteAllText(path + ".events.jsonl", "{}\n");
            factory.Create(_directory, 1, 1, out _).Close();
            Assert.True(File.Exists(path));
            Assert.True(File.Exists(path + ".events.jsonl"));
            Assert.True(File.Exists(path + ".part00000001.jsonl"));
        }
        finally
        {
            other.Close();
        }
    }

    /// <summary>只处理规范时间戳和已知后缀，目录中的备份与任意同前缀文件保持不动。</summary>
    [Fact]
    public void Capacity_IgnoresLookalikeFilesAndSubdirectories()
    {
        var file = Previous(1, 100);
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "saved"));
        string[] keep = [file + ".backup.jsonl", file + ".part01.jsonl",
            Path.Combine(folder.FullName, Path.GetFileName(file)),
            Path.Combine(_directory, "general_game_async_20260230_000000_000003.jsonl"),
            Path.Combine(_directory, "general_game_async_manual.jsonl")];
        foreach (var path in keep)
            File.WriteAllText(path, "keep");
        new RunLogFactory(NullLoggerFactory.Instance).Create(_directory, 1, 1, out _).Close();
        Assert.False(File.Exists(file));
        Assert.All(keep, path => Assert.Equal("keep", File.ReadAllText(path)));
    }

    /// <summary>分段路径冲突时继续追加主文件，不覆盖冲突文件，也不让日志线程报错。</summary>
    [Fact]
    public void Capacity_RotationFailureDoesNotStopRecording()
    {
        var log = new RunLogFactory(NullLoggerFactory.Instance).Create(_directory, 0, 1, out var path);
        var collision = path + ".part00000001.jsonl";
        File.WriteAllText(collision, "untouched");
        log.Submit(new JsonObject { ["thought"] = new string('x', 300 * 1024) }, 1, null);
        log.Submit(new JsonObject { ["thought"] = "continued" }, 2, null);
        log.Close();
        Assert.Equal("untouched", File.ReadAllText(collision));
        Assert.Equal(2, File.ReadLines(path).Count());
    }

    /// <summary>同局写入时旁路文件也占用预算，锁释放后在收尾阶段重新清理。</summary>
    [Fact]
    public void Capacity_RetriesLockedOlderRunWhenClosing()
    {
        var previous = Previous(1, (1 << 20) - 100);
        var log = new RunLogFactory(NullLoggerFactory.Instance).Create(_directory, 0, 1, out var path);
        try
        {
            using var reader = File.Open(previous, FileMode.Open, FileAccess.Read, FileShare.Read);
            log.WriteServerConfig(new JsonObject { ["config"] = new string('a', 256) });
            log.WriteEvent(new JsonObject { ["event"] = "focus" });
            log.Submit(new JsonObject { ["thought"] = "running" }, 1, null);
            Assert.True(SpinWait.SpinUntil(() => new FileInfo(path).Length != 0, TimeSpan.FromSeconds(3)));
            Assert.True(File.Exists(previous));
        }
        finally
        {
            log.Close();
        }
        Assert.False(File.Exists(previous));
        Assert.True(File.Exists(path + ".events.jsonl"));
        Assert.True(File.Exists(path + ".server.jsonl"));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
