using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Infrastructure.Advisor;
using LumineDesk.Infrastructure.ModelServer;
using Microsoft.Extensions.Logging.Abstractions;

namespace LumineDesk.Infrastructure.Tests.ModelServer;

/// <summary>完全离线的视觉、搜索与请求契约测试。</summary>
public sealed class AdvisorApiTests
{
    /// <summary>模型图片的加号和中文直接进入 UTF-8，日志只带长度和速率。解码后 JSON 值原样保留。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1024)]
    public async Task ModelRequestReportsActualUtf8SizeWithoutCopyingPrivateContent(int rate)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var handler = new StubHandler().Json("/v1/chat/completions", """{"choices":[{"message":{"content":"{}"}}]}""");
            using var http = new AdvisorHttp(handler);
            _options.UploadKibPerSecond = rate;
            var model = new AdvisorModel(http, new AdvisorTrace(dir.FullName));
            await model.AssessAsync(_options, new("demo", "短句+私有", [251, 239, 190]), default);
            var request = Assert.Single(handler.Requests);
            var json = Encoding.UTF8.GetString(request.Body);
            Assert.Contains("短句+私有", json);
            Assert.Contains("base64,++++", json);
            Assert.Contains("application/json", request.Headers["Content-Type"]);
            Assert.Equal(request.Body.Length.ToString(), request.Headers["Content-Length"]);
            var first = JsonNode.Parse(request.Body)!["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Equal("短句+私有", JsonNode.Parse(first)!["goal"]!.GetValue<string>());
            var events = File.ReadLines(Assert.Single(dir.GetFiles("*.jsonl")).FullName).Select(s => JsonNode.Parse(s)!);
            var data = events.Single(e => e["kind"]!.ToString() == "model_request")["data"]!.AsObject();
            Assert.Equal(2, data.Count);
            Assert.Equal(rate, data["uploadKibPerSecond"]!.GetValue<int>());
            Assert.Equal(request.Body.Length, data["bytes"]!.GetValue<int>());
        }
        finally { dir.Delete(true); }
    }

    /// <summary>第一段不等待，后续写入分散在时间轴上。取消时中止等待，不发送剩余内容。</summary>
    [Fact]
    public async Task UploadPacingAllowsImmediateCancellationBetweenWrites()
    {
        using var body = new PacedJsonContent(new byte[4096], 1);
        using var stream = new MemoryStream();
        using var stop = new CancellationTokenSource();
        var copy = body.CopyToAsync(stream, stop.Token);
        Assert.Equal(1024, stream.Length);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
        Assert.Equal(1024, stream.Length);
    }

    /// <summary>分段大小不能影响请求长度及末段内容。极高速率也不发生整数溢出。</summary>
    [Theory]
    [InlineData(256)]
    [InlineData(int.MaxValue)]
    public async Task PacedUploadsPreserveAllBytesAndKnownLength(int rate)
    {
        var data = new byte[20503];
        new Random(8).NextBytes(data);
        using var body = new PacedJsonContent(data, rate);
        using var stream = new MemoryStream();
        Assert.Equal(data.Length, body.Headers.ContentLength);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await body.CopyToAsync(stream, default(CancellationToken));
        if (rate == 256) Assert.True(sw.ElapsedMilliseconds >= 50);
        Assert.Equal(data, stream.ToArray());
    }

    /// <summary>关闭实际联网，验证没有可用插件时能区分失败和有效搜索。</summary>
    private sealed class NoProvider : IFreeResearch
    {
        /// <inheritdoc />
        public Task<GuideSource[]> SearchAsync(GuideRequest request, CancellationToken token) => throw new NotSupportedException();
        /// <inheritdoc />
        public Task<string> FetchAsync(string url, int offset, int? length, CancellationToken token) => throw new NotSupportedException();
    }

    /// <summary>测试专用端点与假密钥。</summary>
    private readonly SupervisorSettings _options = new()
    {
        Enabled = true, BaseUrl = "https://model.example/v1", Model = "vision",
        ApiKey = "test-only", SearchEnabled = true, SearchUrl = "https://search.example/search",
    };

    /// <summary>检查请求范围的历史替身，空历史也可验证工具协议。</summary>
    private sealed class History(string run = "run") : IAdvisorHistory
    {
        /// <summary>按实际读取顺序提供回放批次，最新的排在前面。</summary>
        internal ExecutedBatch[]? Executed { get; init; }

        /// <inheritdoc />
        public MotionComparison? Comparison { get; init; }

        /// <inheritdoc />
        public HistoryIndex Index { get; } = new(run, new(80, 1, 80), new(1, 21, 21), new(0, null, null), new(1, 21, 21),
            new Dictionary<string, int> { ["previous"] = 42, ["onDelivery"] = 45, ["later"] = 73 });
        /// <summary>实际收到的模型指令。</summary>
        internal List<HistoryRead> Calls { get; } = [];
        /// <inheritdoc />
        public HistoryPage Read(HistoryRead request)
        {
            Calls.Add(request);
            return request.Kind switch
            {
                "actions" when Executed is not null => new("actions", null, [], Actions: Executed),
                "frames" => new("frames", null, [], Frames: [new(21, 8, [9, 8, 7])]),
                "interactions" when request.Key == "missing" => new("interactions", null, [22], Frames: [],
                    Interactions: [new(22, "missing", 8.1, 8.3, null, null)]),
                "interactions" when request.Key == "WheelUp" => new("interactions", 20, [],
                    Frames: [new(20, 7, [8]), new(21, 8, [9])],
                    Interactions: [new(20, "WheelUp", 7.1, 7.3, 20, 21, WheelClicks: 3)]),
                "interactions" => new("interactions", 20, [], Frames: [new(20, 7, [8]), new(21, 8, [9])],
                    Interactions: [new(20, "x", 7.1, 7.3, 20, 21)]),
                "decisions" => new("decisions", null, [], Decisions: [new(21, 8, "older decision", "executed")]),
                "observations" => new("observations", null, [], Observations:
                    [new(11, new("", "Confirmed route", "", "", "", "success", "attempt", Run: "previous"))]),
                _ => new("actions", 44, [], Actions: [new(44, 5, 6, [new(20, -7, 3, ["a"])])]),
            };
        }
    }

    /// <summary>提交失败只回报已声明字段，既不交接也不复制原始参数。下一次调用仍能正常结束本轮。</summary>
    [Theory]
    [InlineData("record_observation", """{"taskUpdate":{"prerequisite":false,"reason":"private"}}""", "taskUpdate.prerequisite", "string")]
    [InlineData("record_observation", """{"sessionMemory":{"private":"content"}}""", "sessionMemory", "string")]
    [InlineData("send_to_lumine", """{"message":"private","sourceEvidence":[{"sourceId":{}}]}""", "sourceEvidence[].sourceId", "integer")]
    [InlineData("send_to_lumine", """{"message":"private","sourceIds":["invalid"]}""", "sourceIds[]", "integer")]
    [InlineData("send_to_lumine", """{"message":"private","unclosed":""", null, null)]
    [InlineData("record_observation", """["private"]""", null, null)]
    public async Task ReportErrorsOnlyExposeSchemaFields(string name, string arguments, string? field, string? expected)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var tools = new AdvisorTools(_options, new("demo", "goal", [7]), new AdvisorTrace(dir.FullName));
            var messages = new List<object>();
            var calls = new JsonArray(new JsonObject
            {
                ["id"] = "invalid", ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
            });
            Assert.Null(await tools.RespondAsync(calls, messages, default));
            var reply = JsonSerializer.SerializeToNode(messages.Last())!["content"]!.GetValue<string>();
            var trace = File.ReadAllText(Assert.Single(dir.GetFiles("*.jsonl")).FullName);
            Assert.Contains("Nothing recorded or sent", reply);
            Assert.DoesNotContain("private", reply);
            Assert.DoesNotContain("private", trace);
            Assert.DoesNotContain("submitted", trace);
            Assert.Contains("tool_error", trace);
            if (field is null) Assert.Contains("valid JSON object", reply);
            else
            {
                Assert.Contains(field, reply);
                Assert.Contains(expected!, reply);
                Assert.Contains(field, trace);
                Assert.Contains(expected!, trace);
            }
            calls[0]!["function"]!["name"] = "record_observation";
            calls[0]!["function"]!["arguments"] = """{"state":"progress","evidence":"arrived"}""";
            var retry = await tools.RespondAsync(calls, messages, default);
            Assert.Equal("arrived", retry!.Evidence);
            Assert.Empty(retry.Hint);
        }
        finally { dir.Delete(true); }
    }

    /// <summary>即时调用和预读都按模型要求筛选，但工具跟踪不保存检索片段或历史正文。</summary>
    [Fact]
    public async Task ObservationFilterReachesHistoryWithoutDuplicatingItInTrace()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var history = new History(Guid.NewGuid().ToString("N"));
            var query = new HistoryRead("observations", 3, Find: "Test landmark", Outcome: "success");
            var tools = new AdvisorTools(_options, new("game", "goal", [7], history, [query]), new AdvisorTrace(dir.FullName));
            var schema = tools.Schemas().Single(s => s["function"]!["name"]!.ToString() == "read_history");
            var properties = schema["function"]!["parameters"]!["properties"]!;
            Assert.NotNull(properties["find"]);
            Assert.NotNull(properties["outcome"]);
            var content = new List<object>();
            tools.Prefetch(content);
            Assert.Contains("Confirmed route", JsonSerializer.Serialize(content));
            var calls = new JsonArray(new JsonObject
            {
                ["id"] = "lookup", ["function"] = new JsonObject
                {
                    ["name"] = "read_history", ["arguments"] = JsonSerializer.Serialize(query, JsonSerializerOptions.Web),
                },
            });
            var reply = new List<object>();
            await tools.RespondAsync(calls, reply, default);
            Assert.Equal([query, query], history.Calls);
            Assert.Contains("Confirmed route", JsonSerializer.Serialize(reply));
            var trace = File.ReadAllText(Assert.Single(dir.GetFiles("*.jsonl")).FullName);
            Assert.Contains("\"hasFind\":true", trace);
            Assert.Contains("\"observations\":1", trace);
            Assert.DoesNotContain("Test landmark", trace);
            Assert.DoesNotContain("Confirmed route", trace);
        }
        finally { dir.Delete(true); }
    }

    /// <summary>按键查询仅发送所选历史帧，图片字节不写入工具的文字响应。</summary>
    [Theory]
    [InlineData("x", "按下 x")]
    [InlineData("WheelUp", "WheelUp 滚动 3 格")]
    public async Task InteractionToolShowsImagesAlongsideTheCorrespondingAction(string key, string label)
    {
        var history = new History();
        var tools = new AdvisorTools(_options, new("game", "goal", [7], history));
        Assert.Contains("interactions", JsonSerializer.Serialize(tools.Schemas()));
        var query = new HistoryRead("interactions", 1, Key: key, AfterSeconds: .5);
        var calls = new JsonArray(new JsonObject
        {
            ["id"] = "example", ["function"] = new JsonObject
            {
                ["name"] = "read_history", ["arguments"] = JsonSerializer.Serialize(query, JsonSerializerOptions.Web),
            },
        });
        var messages = new List<object>();
        await tools.RespondAsync(calls, messages, default);
        Assert.Equal(query, Assert.Single(history.Calls));
        var reply = JsonNode.Parse(JsonSerializer.Serialize(messages))!;
        var body = JsonNode.Parse(reply[1]!["content"]!.GetValue<string>())!;
        Assert.Equal(21, body["interactions"]![0]!["afterFrameId"]!.GetValue<int>());
        Assert.Equal(20, body["nextBefore"]!.GetValue<int>());
        Assert.DoesNotContain("base64", body.ToJsonString());
        Assert.DoesNotContain("jpeg", body.ToJsonString());
        Assert.Equal(2, reply[2]!["content"]!.AsArray().Count(p => p!["type"]!.ToString() == "image_url"));
        if (key == "WheelUp") Assert.Equal(3, body["interactions"]![0]!["wheelClicks"]!.GetValue<int>());
        Assert.Contains($"操作 20 {label} 前", reply[2]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Contains($"操作 20 {label} 后", reply[2]!["content"]![2]!["text"]!.GetValue<string>());
    }

    /// <summary>等待参数需要用户许可和本轮能力。无参数或自动刷新绝不引发暂停，越权请求不调用取图等待。</summary>
    [Theory]
    [InlineData(true, true, true, "current_frame", "12", 1, 0)]
    [InlineData(true, true, true, "current_frame", "0", 1, 0)]
    [InlineData(true, true, true, "current_frame", null, 0, 1)]
    [InlineData(true, true, true, "read_history", null, 0, 1)]
    [InlineData(true, true, true, "current_frame", "-1", 0, 0)]
    [InlineData(false, true, true, "current_frame", "5", 0, 0)]
    [InlineData(true, false, true, "current_frame", "5", 0, 0)]
    [InlineData(true, true, false, "current_frame", "5", 0, 0)]
    public async Task OnlyExplicitFrameRequestsCanAskForAReviewHold(bool allow, bool append, bool available,
        string tool, string? duration, int expectedHolds, int expectedRefreshes)
    {
        var history = new History();
        var held = new List<double>();
        var refreshed = 0;
        Task<AdvisorView> Inspect(double seconds, CancellationToken _)
        {
            held.Add(seconds);
            return Task.FromResult(new AdvisorView([5], 100, 8, history, HoldRemainingSeconds: seconds));
        }
        _options.AllowTimedWait = allow;
        var tools = new AdvisorTools(_options, new("game", "goal", [1], history,
            Refresh: _ => Task.FromResult(new AdvisorView([5], 99 + ++refreshed, 8, history)), CanAppend: append,
            PreviousObservation: new("", "Changed", "", "", "", "unknown", "undelivered"),
            RefreshWithHold: available ? Inspect : null));
        var enabled = allow && append && available;
        var schema = tools.Schemas().Single(t => t["function"]!["name"]!.ToString() == "current_frame");
        Assert.Equal(enabled, schema.ToString().Contains("holdSeconds"));
        Assert.Equal(enabled, tools.FrameReview.Contains("holdSeconds"));
        var arguments = tool == "read_history" ? """{"kind":"frames","count":1}""" :
            duration is null ? "{}" : "{\"holdSeconds\":" + duration + "}";
        var calls = new JsonArray(new JsonObject
        {
            ["id"] = "frame", ["function"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments },
        });
        var messages = new List<object>();
        Assert.Null(await tools.RespondAsync(calls, messages, default));
        Assert.Equal(expectedRefreshes, refreshed);
        Assert.Equal(expectedHolds, held.Count);
        if (held.Count > 0)
        {
            Assert.Equal(double.Parse(duration!, System.Globalization.CultureInfo.InvariantCulture), held[0]);
            var body = JsonNode.Parse(JsonSerializer.Serialize(messages))![1]!["content"]!.GetValue<string>();
            Assert.Equal(held[0], JsonNode.Parse(body)!["holdRemainingSeconds"]!.GetValue<double>());
        }
    }

    /// <summary>核实工具自动或主动刷新后，模型从新图旁读到最新倒计时，包括计时已到而输入已恢复的情况。</summary>
    [Theory]
    [InlineData(true, 2.25)]
    [InlineData(false, 2.25)]
    [InlineData(false, 0)]
    public async Task RefreshedImageCarriesLiveReviewTiming(bool explicitCall, double remaining)
    {
        var history = new History();
        _options.AllowTimedWait = true;
        var tools = new AdvisorTools(_options, new("demo", "goal", [7], history,
            Refresh: _ => Task.FromResult(new AdvisorView([6], 102, 12, history, WaitRemainingSeconds: remaining,
                ReviewElapsedSeconds: 12.75)), WaitRemainingSeconds: 15,
            RefreshWithHold: (_, _) => throw new InvalidOperationException()));
        var calls = new JsonArray(new JsonObject
        {
            ["id"] = "id", ["function"] = new JsonObject
            {
                ["name"] = explicitCall ? "current_frame" : "read_history",
                ["arguments"] = explicitCall ? "{}" : """{"kind":"frames","count":1}""",
            },
        });
        var messages = new List<object>();
        Assert.Null(await tools.RespondAsync(calls, messages, default));
        var items = JsonNode.Parse(JsonSerializer.Serialize(messages[^1]))!["content"]!.AsArray();
        var caption = items[^2]!["text"]!.GetValue<string>();
        Assert.Contains("\"waitRemainingSeconds\":" + JsonSerializer.Serialize(remaining), caption);
        Assert.Contains("\"reviewElapsedSeconds\":12.75", caption);
        Assert.Contains("current_frame(holdSeconds)", caption);
        if (explicitCall)
        {
            var reply = JsonNode.Parse(JsonSerializer.Serialize(messages[1]))!["content"]!.GetValue<string>();
            Assert.Equal(remaining, JsonNode.Parse(reply)!["waitRemainingSeconds"]!.GetValue<double>());
        }
    }

    /// <summary>历史图片之后补充实时图，同批只在最后一次读图后补一次。显式刷新后的文字查询不引发重复刷新。</summary>
    [Theory]
    [InlineData("frames", 1, 1)]
    [InlineData("interactions", 1, 2)]
    [InlineData("frames,interactions", 1, 3)]
    [InlineData("frames,current_frame,actions", 1, 1)]
    [InlineData("current_frame,frames", 2, 1)]
    [InlineData("actions,decisions", 0, 0)]
    [InlineData("missing", 0, 0)]
    public async Task AHistoryPictureBatchEndsOnLiveEvidence(string kinds, int expectedRefreshes, int expectedHistoryImages)
    {
        var history = new History();
        var refreshed = 0;
        var tools = new AdvisorTools(_options, new("game", "goal", [7], history, FrameId: 24,
            Refresh: _ => Task.FromResult(new AdvisorView([6], 24 + ++refreshed, 10, history))));
        var calls = new JsonArray();
        foreach (var kind in kinds.Split(','))
        {
            var live = kind == "current_frame";
            var request = kind == "missing" ? new HistoryRead("interactions", 1, Key: "missing") : new HistoryRead(kind, 1, Key: "x");
            calls.Add(new JsonObject
            {
                ["id"] = $"id{calls.Count}", ["function"] = new JsonObject
                {
                    ["name"] = live ? "current_frame" : "read_history",
                    ["arguments"] = live ? "{}" : JsonSerializer.Serialize(request, JsonSerializerOptions.Web),
                },
            });
        }
        var messages = new List<object>();
        Assert.Null(await tools.RespondAsync(calls, messages, default));
        Assert.Equal(expectedRefreshes, refreshed);
        Assert.Equal(calls.Count + 1 + (expectedRefreshes > 0 ? 1 : 0), messages.Count);
        if (expectedRefreshes == 0) return;
        var content = JsonNode.Parse(JsonSerializer.Serialize(messages[^1]))!["content"]!.AsArray();
        Assert.Equal(expectedHistoryImages + expectedRefreshes, content.Count(p => p!["type"]!.ToString() == "image_url"));
        Assert.Contains($"Current frame ID {24 + expectedRefreshes}", content[^2]!["text"]!.GetValue<string>());
        Assert.Equal("data:image/jpeg;base64,Bg==", content[^1]!["image_url"]!["url"]!.GetValue<string>());
    }

    /// <summary>按上次观察和当前步骤两者中较新的起点展示输入，排除尚不可见的动作。回查时机和范围留给助手。</summary>
    [Theory]
    [InlineData("run", 45, 30, 74, true, true)]
    [InlineData("run", 43, 46, 74, false, true)]
    [InlineData("run", 45, 30, 73, true, false)]
    [InlineData("run", 75, 30, 76, false, false)]
    [InlineData("other", 45, 30, 74, false, false)]
    public void RecentKeysAreOnlyASummaryOfVisibleInput(string run, int prior, int start, int frame,
        bool onDelivery, bool later)
    {
        var history = new History();
        var note = new ProgressNote("", "", "", "", "", "unknown", "watching", FrameId: prior, Run: run);
        var tools = new AdvisorTools(_options, new("game", "goal", [1], history, PreviousObservation: note,
            TaskStart: new(start, 1, "entry")));
        var content = new List<object>();
        tools.AppendRecentKeys(content, history, frame);
        Assert.Empty(history.Calls);
        if (!onDelivery && !later)
        {
            Assert.Empty(content);
            return;
        }
        var caption = JsonSerializer.SerializeToNode(Assert.Single(content))!["text"]!.GetValue<string>();
        Assert.DoesNotContain("previous", caption);
        Assert.Equal(onDelivery, caption.Contains("\"onDelivery\":45"));
        Assert.Equal(later, caption.Contains("\"later\":73"));
        Assert.Contains("interactions", caption);
    }

    /// <summary>无调用时不传历史；模型自主选取多类记录，历史图片与当前图独立且不重复编码。</summary>
    [Fact]
    public async Task ModelSelectsPagesThenPrefetchesOnlyWhatItAskedFor()
    {
        var handler = new StubHandler();
        using var http = new AdvisorHttp(handler);
        var model = new AdvisorModel(http);
        var history = new History();
        const string path = "/v1/chat/completions";
        var input = new AdvisorInput("game", "goal", [1, 2, 3], history);
        var answer = """{"state":"waiting","objective":"x","evidence":"y","plan":"z","outcome":"unknown","nextRead":[{"kind":"decisions","count":15}]}""";
        var done = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answer } } } });
        var calls = new[] { new HistoryRead("actions", 37, 81), new HistoryRead("frames", 1, Ids: [21]) }
            .Select((r, i) => new { id = $"call{i}", type = "function", function = new
                { name = "read_history", arguments = JsonSerializer.Serialize(r, JsonSerializerOptions.Web) } }).ToArray();
        handler.Json(path, JsonSerializer.Serialize(new { choices = new[] { new { message = new { tool_calls = calls } } } }),
            configure: _ => handler.Json(path, done));
        var result = await model.AssessAsync(_options, input, default);
        Assert.Equal(2, result.ReadCount);
        Assert.Equal(new HistoryRead("actions", 37, 81), history.Calls[0]);
        Assert.Equal([21], history.Calls[1].Ids);
        var first = Encoding.UTF8.GetString(handler.Requests[0].Body);
        Assert.Contains("read_history", first);
        Assert.DoesNotContain("older decision", first);
        Assert.DoesNotContain("data:image/jpeg;base64,CQgH", first);
        var messages = JsonNode.Parse(handler.Requests[1].Body)!["messages"]!.AsArray();
        Assert.Equal("call0", messages[3]!["tool_call_id"]!.GetValue<string>());
        Assert.Contains("\"wheel\":3", messages[3]!["content"]!.GetValue<string>());
        Assert.Contains("data:image/jpeg;base64,CQgH", messages.Last()!.ToJsonString());
        var next = await model.AssessAsync(_options, input with { Prefetch = result.NextRead }, default);
        Assert.Equal(1, next.ReadCount);
        Assert.Equal(15, history.Calls.Last().Count);
        Assert.Contains("older decision", Encoding.UTF8.GetString(handler.Requests.Last().Body));
    }

    /// <summary>模型可完全不读取历史。工具接口不允许任意名称或路径。</summary>
    [Fact]
    public async Task ToolAccessIsOptionalAndWhitelisted()
    {
        var handler = new StubHandler();
        using var http = new AdvisorHttp(handler);
        var model = new AdvisorModel(http);
        var history = new History();
        var input = new AdvisorInput("game", "goal", [1], history);
        var answer = """{"state":"waiting","objective":"x","evidence":"y","plan":"z","outcome":"unknown"}""";
        handler.Json("/v1/chat/completions", JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answer } } } }));
        Assert.Equal(0, (await model.AssessAsync(_options, input, default)).ReadCount);
        handler.Json("/v1/chat/completions", """{"choices":[{"message":{"tool_calls":[{"id":"x","function":{"name":"read_file","arguments":"{}"}}]}}]}""");
        await Assert.ThrowsAsync<JsonException>(() => model.AssessAsync(_options, input, default));
        Assert.Empty(history.Calls);
    }

    /// <summary>兼容聊天接口，直接复用 JPEG 字节，测试连接只能用合成图。</summary>
    [Fact]
    public async Task VisionUsesConfiguredApiAndUnmodifiedFrame()
    {
        var handler = new StubHandler();
        using var http = new AdvisorHttp(handler);
        var model = new AdvisorModel(http);
        handler.Json("/v1/chat/completions", """{"choices":[{"message":{"content":"{\"left\":\"red\",\"right\":\"blue\"}"}}]}""");
        Assert.True(await model.ProbeAsync(_options, default));
        Assert.Contains("data:image/png", Encoding.UTF8.GetString(handler.Requests.Single().Body));
        var content = """{"state":"progress","objective":"room","evidence":"door","plan":"open","outcome":"unknown"}""";
        handler.Json("/v1/chat/completions", JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } }));
        var value = await model.AssessAsync(_options, new AdvisorInput("game", "goal", [1, 2, 3]), default);
        Assert.Equal("room", value.Objective);
        var request = handler.Requests.Last();
        Assert.Equal("Bearer test-only", request.Headers["Authorization"]);
        Assert.Contains("data:image/jpeg;base64,AQID", Encoding.UTF8.GetString(request.Body));
    }

    /// <summary>不替服务选择强度。连接测试和工具往返全程保留同一份配置快照。</summary>
    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(" low ", "low")]
    [InlineData(" max ", "max")]
    [InlineData("none", "none")]
    public async Task OptionalReasoningEffortAppliesToProbeAndToolFollowup(string value, string? expected)
    {
        const string path = "/v1/chat/completions";
        var handler = new StubHandler()
            .Json(path, """{"choices":[{"message":{"content":"{\"left\":\"red\",\"right\":\"blue\"}"}}]}""");
        using var http = new AdvisorHttp(handler);
        var model = new AdvisorModel(http);
        _options.ReasoningEffort = value;
        var copy = _options.Copy();
        _options.ReasoningEffort = "other";
        Assert.Equal(expected == "max" ? 240 : 100, AdvisorHttp.ChatTimeoutSeconds(copy));
        Assert.True(await model.ProbeAsync(copy, default));
        handler.Json(path, """{"choices":[{"message":{"tool_calls":[{"id":"x","function":{"name":"read_history","arguments":"{\"kind\":\"actions\",\"count\":1}"}}]}}]}""",
            configure: _ => handler.Json(path, """{"choices":[{"message":{"content":"{}"}}]}"""));
        await model.AssessAsync(copy, new("game", "goal", [1], new History()), default);
        Assert.Equal(3, handler.Requests.Count);
        foreach (var request in handler.Requests)
        {
            var payload = JsonNode.Parse(request.Body)!.AsObject();
            Assert.Equal(expected is not null, payload.ContainsKey("reasoning_effort"));
            Assert.Equal(expected, payload["reasoning_effort"]?.GetValue<string>());
        }
    }

    /// <summary>同局真实输入与上次交接对齐，不能把之前或其他局的动作当作执行证据。</summary>
    [Theory]
    [InlineData("run")]
    [InlineData("other")]
    public async Task KeysSinceDeliveryUseTheActualFrameAndRun(string run)
    {
        var handler = new StubHandler().Json("/v1/chat/completions", """{"choices":[{"message":{"content":"{}"}}]}""");
        using var http = new AdvisorHttp(handler);
        var attempt = new ProgressNote("Leave", "", "", "Open door", "Outside", "pending", "attempt", FrameId: 45, Run: run);
        await new AdvisorModel(http).AssessAsync(_options, new("game", "goal", [1], new History(), LastDelivery: attempt), default);
        var request = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
        var data = JsonNode.Parse(request["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>())!;
        var keys = data["keysSinceDelivery"];
        if (run != "run") Assert.Null(keys);
        else
        {
            Assert.Null(keys!["previous"]);
            Assert.Equal(45, keys["onDelivery"]!["lastExecutedFrameId"]!.GetValue<int>());
            Assert.Equal(73, keys["later"]!["lastExecutedFrameId"]!.GetValue<int>());
        }
    }

    /// <summary>同一回执先看到三次短按，刷新后才有真正的长距离移动。送达前、未结束和当前帧的动作均不可冒充结果。</summary>
    [Fact]
    public async Task ExecutionFeedbackPairsTheDeliveredImageWithEachReview()
    {
        const string path = "/v1/chat/completions";
        var handler = new StubHandler();
        handler.Json(path, """{"choices":[{"message":{"tool_calls":[{"id":"id1","type":"function","function":{"name":"current_frame","arguments":"{}"}}]}}]}""",
            configure: _ => handler.Json(path, """{"choices":[{"message":{"content":"{}"}}]}"""));
        using var http = new AdvisorHttp(handler);
        var history = new History
        {
            Comparison = new(new(25, 9.5, [1]), 0.5, 1, 777, 0, ["w"]),
            Executed =
            [
                new(30, 11, 11.2, [new(999, 0, 0, ["s"])]),
                new(28, 10.3, null, [new(888, 0, 0, ["q"])]),
                new(25, 9.9, 10.1, [new(-140, 0, 0, ["LMB"])]),
                new(23, 9, 9.2, [new(9, 0, 0, ["LMB"])]),
                new(22, 8.6, 8.8, [new(0, 0, 0, ["LMB"]), new(-320, 2, 0, [])]),
                new(21, 8.1, 8.3, [new(-7, 0, 0, ["LMB"])], RetainedKeys: []),
                new(20, 7.8, 8.0, [new(-350, 0, 0, ["LMB"])]),
            ],
        };
        var note = new ProgressNote("", "", "", "move left", "panel shifts", "pending", "attempt",
            At: 8, FrameId: 21, Run: "run", TurnId: "turn", SourceFrameId: 14, SourceAt: 6);
        var input = new AdvisorInput("game", "goal", [2], history, FrameId: 26, At: 10,
            Refresh: _ => Task.FromResult(new AdvisorView([3], 30, 12, history)), LastDelivery: note, StepDeliveries: 1);
        var report = await new AdvisorModel(http).AssessAsync(_options, input, default);
        Assert.Equal("unknown", report.Outcome);
        var messages = JsonNode.Parse(handler.Requests.Last().Body)!["messages"]!.AsArray();
        foreach (var (message, frame, image, batches) in new[] { (messages[1], 26, "Ag==", 3), (messages.Last(), 30, "Aw==", 4) })
        {
            var parts = message!["content"]!.AsArray();
            var text = parts[frame == 26 ? 0 : parts.Count - 2]!["text"]!.GetValue<string>();
            var context = JsonNode.Parse(text[text.IndexOf('{')..(text.LastIndexOf('}') + 1)])!;
            var delivery = context["lastDelivery"]!;
            Assert.Equal("turn", delivery["turnId"]!.GetValue<string>());
            Assert.Equal("move left", delivery["attempt"]!.GetValue<string>());
            Assert.Equal("panel shifts", delivery["expected"]!.GetValue<string>());
            Assert.Equal(14, delivery["frames"]!["source"]!["id"]!.GetValue<int>());
            Assert.Equal(21, delivery["frames"]!["delivery"]!["id"]!.GetValue<int>());
            Assert.Equal(frame, delivery["frames"]!["review"]!["id"]!.GetValue<int>());
            var executed = delivery["execution"]!;
            Assert.Equal(batches, executed["completedBatches"]!.GetValue<int>());
            var segments = executed["segments"]!.AsArray();
            Assert.Equal(frame == 26 ? new[] { -7, 0, -320, 9 } : [-7, 0, -320, 9, -140],
                segments.Select(s => s!["dx"]!.GetValue<int>()).ToArray());
            Assert.Empty(segments[2]!["keys"]!.AsArray());
            Assert.Equal("LMB", segments[0]!["keys"]![0]!.GetValue<string>());
            Assert.DoesNotContain("jpeg", text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, parts.Count(p => p!["type"]!.GetValue<string>() == "image_url"));
            Assert.EndsWith("CQgH", parts[^3]!["image_url"]!["url"]!.GetValue<string>());
            Assert.EndsWith(image, parts[^1]!["image_url"]!["url"]!.GetValue<string>());
        }
    }

    /// <summary>只合并相邻且确实保留的组合。松开、断档、滚轮和额外延长均按实记录。</summary>
    [Fact]
    public void ExecutionFeedbackKeepsSeparatePressesAndRetainedMotion()
    {
        var history = new History { Executed =
        [
            new(9, 6, 7, [new(1, 2, 0, ["w"])], RetainedKeys: ["w"]),
            new(7, 4, 5, [new(3, 4, 0, ["w"])], RetainedKeys: ["w"]),
            new(6, 3, 4, [new(-45, 2, -1, ["w"]), new(0, 0, 0, []), new(0, 0, 0, ["w"])],
                ExtendedKeys: ["w"], ExtensionMs: 17.5, RetainedKeys: []),
            new(5, 2, 3, [new(-60, -2, 3, ["w"])], RetainedKeys: ["w"]),
        ] };
        var result = ExecutionFeedback.Collect(history, 5, 10, 7);
        Assert.Equal(4, result.CompletedBatches);
        Assert.Equal(4, result.Segments.Count);
        var move = result.Segments[0];
        Assert.Equal((5, 6, 2), (move.From, move.To, move.Slices));
        Assert.Equal((-105L, 0L, 3L, 1L), (move.Dx, move.Dy, move.WheelUp, move.WheelDown));
        Assert.Equal(17.5, result.Segments[1].ExtraHoldMs);
        Assert.Equal("w", Assert.Single(result.RetainedAfterLastBatch!));
        Assert.Null(result.DeliveryFrame);
    }

    /// <summary>已送达但没有完成批次与已执行空批次不同。已结算、换步、跨局都不追加反馈。</summary>
    [Fact]
    public void FeedbackDoesNotInventExecutionOrReviveAnEarlierDelivery()
    {
        var note = new ProgressNote("", "", "", "move", "", "pending", "attempt", FrameId: 45, Run: "run");
        var history = new History { Executed = [new(45, 8, 9, [new(0, 0, 0, [])])] };
        var input = new AdvisorInput("game", "goal", [1], history, LastDelivery: note, StepDeliveries: 1);
        var tools = new AdvisorTools(_options, input);
        Assert.Equal(0, tools.ExecutionSinceDelivery(history, 47, 8.8)!.CompletedBatches);
        var idle = tools.ExecutionSinceDelivery(history, 48, 10)!;
        Assert.Equal(1, idle.CompletedBatches);
        Assert.Empty(idle.Segments);
        Assert.Null(tools.ExecutionSinceDelivery(new History("other"), 48, 10));
        foreach (var stale in new[] { input with { LastDelivery = null }, input with { StepDeliveries = 0 },
            input with { TaskStart = new(46, 9, "") }, input with { LastDelivery = note with { Outcome = "success" } } })
            Assert.Null(new AdvisorTools(_options, stale).ExecutionSinceDelivery(history, 48, 10));
    }

    /// <summary>精简观察仍需验证刚送达的建议。上局、上步和已结算的建议不能再认领本次结果。</summary>
    [Theory]
    [InlineData("run", 1, 10, "pending", true)]
    [InlineData("run", 0, 10, "pending", false)]
    [InlineData("run", 1, 21, "pending", false)]
    [InlineData("other", 1, 10, "pending", false)]
    [InlineData("run", 1, 10, "success", false)]
    public async Task LiveGuidesPreserveOnlyThePendingStepExpectation(string run, int deliveries, int start,
        string outcome, bool current)
    {
        _options.Provider = SearchProvider.Community;
        var handler = new StubHandler().Json("/v1/chat/completions",
            """{"choices":[{"message":{"content":"{\"outcome\":\"failed\",\"evidence\":\"door is closed\"}"}}]}""");
        using var http = new AdvisorHttp(handler);
        var note = new ProgressNote("old", "prior guess", "prior plan", "ring bell", "gate opens",
            outcome, "attempt", FrameId: 17, Run: run);
        var lookup = new GuideLookup("Trip", "Open gate", 1, 1, false, Passages: [new("Trip", "Test the bell", true)]);
        var input = new AdvisorInput("game", "goal", [1], new History(), At: 21, Search: new GuideSearch(http),
            TrackedTask: "Open gate", LastDelivery: note, LastStepSearch: lookup, TaskStart: new(start, 5, "old guess"),
            StepDeliveries: deliveries);
        var assessment = await new AdvisorModel(http).AssessAsync(_options, input, default);
        var payload = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
        var text = payload["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>();
        var delivery = JsonNode.Parse(text)!["lastDelivery"]!;
        Assert.Equal(current ? "ring bell" : null, delivery["attempt"]?.GetValue<string>());
        Assert.Equal(current ? "gate opens" : null, delivery["expected"]?.GetValue<string>());
        Assert.Equal(current ? "failed" : "unknown", assessment.Outcome);
        Assert.DoesNotContain("prior guess", text);
        Assert.DoesNotContain("prior plan", text);
    }

    /// <summary>匹配攻略后仅携带本局本步已确认的失败动作和观察结果，不引入当时的计划和预期。</summary>
    [Theory]
    [InlineData("run", 2, 10, "failed", true)]
    [InlineData("run", 0, 10, "failed", false)]
    [InlineData("other", 2, 10, "failed", false)]
    [InlineData("run", 1, 18, "failed", false)]
    [InlineData("run", 1, 10, "pending", false)]
    public async Task FailureEvidenceStaysWithTheActiveGuideStep(string run, int count, int start,
        string outcome, bool show)
    {
        _options.Provider = SearchProvider.Community;
        var handler = new StubHandler().Json("/v1/chat/completions", """{"choices":[{"message":{"content":"{}"}}]}""");
        using var http = new AdvisorHttp(handler);
        var note = new ProgressNote("old", "returned to entrance", "old plan", "take ramp", "old expected",
            outcome, "attempt", FrameId: 17, Run: run);
        var lookup = new GuideLookup("Trip", "Hall", 1, 1, false, Passages: [new("Trip", "Try stairs", true)]);
        var input = new AdvisorInput("game", "goal", [1], new History(), At: 21, Search: new GuideSearch(http),
            TrackedTask: "Hall", LastFailedAttempt: note, LastStepSearch: lookup, TaskStart: new(start, 1, "lobby"),
            StepDeliveries: count);
        await new AdvisorModel(http).AssessAsync(_options, input, default);
        var request = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
        var text = request["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>();
        var failure = JsonNode.Parse(text)!["lastFailedAttempt"];
        Assert.Equal(show ? "take ramp" : null, failure?["failedSuggestion"]?.GetValue<string>());
        Assert.Equal(show ? "returned to entrance" : null, failure?["observedResult"]?.GetValue<string>());
        Assert.DoesNotContain("old expected", text);
        Assert.DoesNotContain("old plan", text);
    }

    /// <summary>同一步的资料贴近当前帧，过去的文字由助手选择调阅。仍能看到回执状态与计时。</summary>
    [Fact]
    public async Task CommunityPassagesAreOnlyPrefilledForTheAssistant()
    {
        _options.Provider = SearchProvider.Community;
        var handler = new StubHandler().Json("/v1/chat/completions", """{"choices":[{"message":{"content":"{}"}}]}""");
        using var http = new AdvisorHttp(handler);
        var note = new ProgressNote("old", "old guess", "old plan", "old advice", "old expected", "failed", "attempt", FrameId: 17);
        var lookup = new GuideLookup("Trip", "Open gate", 1, 1, false, Passages: [new("Trip", "Test the bell", true)]);
        var input = new AdvisorInput("game", "goal", [1], new History(), At: 21, Search: new GuideSearch(http),
            TrackedTask: "Open gate", LastDelivery: note, LastStepSearch: lookup, TaskStart: new(3, 5, "old guess"),
            PreviousObservation: note with { State = "progress", GoalChange = "One bell rang" });
        var assessment = await new AdvisorModel(http).AssessAsync(_options, input, default);
        var request = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
        var content = request["messages"]![1]!["content"]!.AsArray();
        var first = JsonNode.Parse(content[0]!["text"]!.GetValue<string>())!;
        Assert.Equal(17, first["lastDelivery"]!["frameId"]!.GetValue<int>());
        Assert.Equal("One bell rang", first["previousObservation"]!["goalChange"]!.GetValue<string>());
        Assert.Null(first["lastDelivery"]!["goalChange"]);
        Assert.Equal("failed", first["lastDelivery"]!["outcome"]!.GetValue<string>());
        Assert.Equal(16, first["taskStart"]!["elapsedSeconds"]!.GetValue<int>());
        Assert.DoesNotContain("old guess", content.ToJsonString());
        Assert.DoesNotContain("old advice", content.ToJsonString());
        Assert.Contains("Test the bell", content[^2]!["text"]!.GetValue<string>());
        Assert.Contains("read_history", request["tools"]!.ToJsonString());
        Assert.Empty(assessment.Hint);
    }

    /// <summary>攻略和精简历史同时出现时，起点的简短进展随取图保留，不带回旧路线。受阻提示仅在允许暂停时出现。</summary>
    [Theory]
    [InlineData("blocked", true, true)]
    [InlineData("blocked", false, false)]
    [InlineData("progress", true, false)]
    public async Task GuideKeepsEntryProgressWhenRefreshing(string state, bool allow, bool notice)
    {
        _options.Provider = SearchProvider.Community;
        _options.AllowTimedWait = allow;
        const string chat = "/v1/chat/completions";
        var handler = new StubHandler();
        handler.Json(chat, """{"choices":[{"message":{"tool_calls":[{"id":"id1","type":"function","function":{"name":"current_frame","arguments":"{}"}}]}}]}""",
            configure: _ => handler.Json(chat, """{"choices":[{"message":{"content":"{}"}}]}"""));
        using var http = new AdvisorHttp(handler);
        var lookup = new GuideLookup("Trip", "Hall", 1, 1, false, Passages: [new("Trip", "Try the door", true)]);
        var input = new AdvisorInput("game", "goal", [1], new History(), At: 21, Search: new GuideSearch(http),
            Refresh: _ => Task.FromResult(new AdvisorView([2], 22, 25, new History())),
            RefreshWithHold: (_, _) => throw new InvalidOperationException(),
            PreviousObservation: new("", "old route", "", "", "", "unknown", state),
            TrackedTask: "Hall", LastStepSearch: lookup, TaskStart: new(3, 5, "old route", "Two clues collected"));
        await new AdvisorModel(http).AssessAsync(_options, input, default);
        var messages = JsonNode.Parse(handler.Requests.Last().Body)!["messages"]!.AsArray();
        var first = messages[1]!["content"]!.AsArray();
        var start = JsonNode.Parse(first[0]!["text"]!.GetValue<string>())!["taskStart"]!;
        Assert.Equal("Two clues collected", start["goalChangeAtStart"]!.GetValue<string>());
        Assert.Equal(notice, first.ToJsonString().Contains("holdSeconds"));
        Assert.DoesNotContain("old route", messages.ToJsonString());
        Assert.Contains("\"goalChangeAtStart\":\"Two clues collected\"", messages.Last()!["content"]![0]!["text"]!.GetValue<string>());
    }

    /// <summary>站内资料命中时，近似画面保留已核对的成败证据，旧的计划和预期均不重复。</summary>
    [Theory]
    [InlineData("success", true)]
    [InlineData("failed", true)]
    [InlineData("pending", false)]
    [InlineData(null, false)]
    public void MatchedSceneKeepsOnlyVerifiedOutcomeEvidence(string? outcome, bool show)
    {
        _options.Provider = SearchProvider.Community;
        using var http = new AdvisorHttp(new StubHandler());
        var search = new GuideLookup("Route", "Return", 1, 1, false, Passages: [new("Route", "Enter", true)]);
        var tools = new AdvisorTools(_options, new("game", "goal", [1], new History(),
            TrackedTask: "Return", Search: new GuideSearch(http), LastStepSearch: search));
        var earlier = new EarlierView(12, 42, 30, 9, "old guess", "old hint", "old expectation", outcome, "Gate unlocked");
        var text = JsonSerializer.Serialize(tools.EarlierSummary(earlier));
        Assert.Equal(show, text.Contains("Gate unlocked"));
        Assert.DoesNotContain("old ", text);
    }

    /// <summary>来源画面淘汰后仍可比较当前与开始时的真实时间和文字。重新取图按最新时间计算。</summary>
    [Fact]
    public async Task CurrentAndRefreshedFramesShowElapsedTimeAfterImageEviction()
    {
        const string chat = "/v1/chat/completions";
        var handler = new StubHandler();
        handler.Json(chat, """{"choices":[{"message":{"tool_calls":[{"id":"id1","type":"function","function":{"name":"current_frame","arguments":"{}"}}]}}]}""",
            configure: _ => handler.Json(chat, """{"choices":[{"message":{"content":"{}"}}]}"""));
        using var http = new AdvisorHttp(handler);
        var match = new EarlierView(7, 3156, 54, 2, "Back at pier", "Try again", "gate opens", "failed", "gate locked");
        await new AdvisorModel(http).AssessAsync(_options,
            new("game", "goal", [5], FrameId: 3453, At: 160, TrackedTask: "Approach marker",
                Refresh: _ => Task.FromResult(new AdvisorView([6], 3592, 187, new History(), match with { FrameId = 3430 })),
                TaskStart: new(3139, 100, "336 m"), ClosestEarlierView: match), default);
        var request = JsonNode.Parse(handler.Requests.Last().Body)!;
        var messages = request["messages"]!.AsArray();
        var first = JsonNode.Parse(messages[1]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Null(first["trackedTaskFrameId"]);
        Assert.Equal(3139, first["taskStart"]!["frameId"]!.GetValue<int>());
        Assert.Equal("336 m", first["taskStart"]!["evidence"]!.GetValue<string>());
        Assert.Equal(60, first["taskStart"]!["elapsedSeconds"]!.GetValue<double>());
        Assert.Equal(3156, first["closestEarlierView"]!["frameId"]!.GetValue<int>());
        Assert.Equal("gate locked", first["closestEarlierView"]!["outcomeEvidence"]!.GetValue<string>());
        Assert.Contains("\"frameId\":3430", messages.Last()!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Contains("\"elapsedSeconds\":87", messages.Last()!["content"]![0]!["text"]!.GetValue<string>());
    }

    /// <summary>首图与更新都按时间排列，标明输入，日志不包含图像。</summary>
    [Fact]
    public async Task ShowsMovementBeforeEachCurrentViewInChronologicalOrder()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            const string chat = "/v1/chat/completions";
            var handler = new StubHandler();
            handler.Json(chat, """{"choices":[{"message":{"tool_calls":[{"id":"id1","type":"function","function":{"name":"current_frame","arguments":"{}"}}]}}]}""",
                configure: _ => handler.Json(chat, """{"choices":[{"message":{"content":"{}"}}]}"""));
            using var http = new AdvisorHttp(handler);
            var one = new History { Comparison = new(new(13, 79, [1]), 1, 2, 13, -3, ["a"]) };
            var two = new History { Comparison = new(new(23, 82, [3]), 1, 3, 0, 0, ["w"]) };
            await new AdvisorModel(http, new(directory.FullName)).AssessAsync(_options,
                new("game", "goal", [2], one, FrameId: 17, At: 80,
                    Refresh: _ => Task.FromResult(new AdvisorView([4], 27, 83, two))), default);
            var messages = JsonNode.Parse(handler.Requests.Last().Body)!["messages"]!.AsArray();
            foreach (var (message, before, after, dx) in new[] { (messages[1], "AQ==", "Ag==", 13),
                         (messages.Last(), "Aw==", "BA==", 0) })
            {
                var parts = message!["content"]!.AsArray();
                Assert.Contains("\"mouseDx\":" + dx, parts[^4]!["text"]!.GetValue<string>());
                Assert.EndsWith(before, parts[^3]!["image_url"]!["url"]!.GetValue<string>());
                Assert.Contains("Current frame", parts[^2]!["text"]!.GetValue<string>());
                Assert.EndsWith(after, parts[^1]!["image_url"]!["url"]!.GetValue<string>());
            }
            var log = File.ReadAllText(Assert.Single(directory.GetFiles()).FullName);
            Assert.Contains("\"comparisonFrame\":13", log);
            Assert.Contains("\"comparisonFrame\":23", log);
            Assert.DoesNotContain("base64", log);
        }
        finally { directory.Delete(true); }
    }

    /// <summary>参考资料作为观察数据交给助手，不取代原始目标或进入系统指令与工具日志。</summary>
    [Fact]
    public async Task SessionReferenceStaysOutOfInstructionsAndToolLog()
    {
        const string reference = "public-note-for-run-only";
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var handler = new StubHandler().Json("/v1/chat/completions", """{"choices":[{"message":{"content":"{}"}}]}""");
            using var http = new AdvisorHttp(handler);
            var model = new AdvisorModel(http, new(dir.FullName));
            await model.AssessAsync(_options, new("game", "original", [5], SessionReference: reference), default);
            var request = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
            Assert.DoesNotContain(reference, request["messages"]![0]!.ToString());
            var data = JsonNode.Parse(request["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal("original", data["goal"]!.ToString());
            Assert.Equal(reference, data["sessionReference"]!.ToString());
            var trace = File.ReadAllText(Assert.Single(dir.GetFiles()).FullName);
            Assert.Contains("\"hasSessionReference\":true", trace);
            Assert.DoesNotContain(reference, trace);
        }
        finally { dir.Delete(true); }
    }

    /// <summary>订阅只能读取本局公开资料，后续观察识别替换和清空。非订阅和无效文件回退到启动资料。</summary>
    [Fact]
    public async Task LiveReferenceRefreshesOnlyOnOptedInRun()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var run = Guid.NewGuid().ToString("N");
            var trace = new AdvisorTrace(dir.FullName);
            var file = Path.Combine(dir.FullName, run + ".reference.txt");
            var input = new AdvisorInput("game", "original", [5], new History(run),
                SessionReference: "first", AllowReferenceUpdates: true);
            Assert.Equal("first", trace.Reference(input));
            File.WriteAllText(file, "current public guide");
            Assert.Equal("first", trace.Reference(input with { AllowReferenceUpdates = false }));
            Assert.Equal("first", trace.Reference(input with { History = new History(Guid.NewGuid().ToString("N")) }));
            Assert.Equal("first", trace.Reference(input with { History = new History("../" + run) }));
            var handler = new StubHandler().Json("/v1/chat/completions", """{"choices":[{"message":{"content":"{}"}}]}""");
            using var http = new AdvisorHttp(handler);
            var model = new AdvisorModel(http, trace);
            foreach (var text in new[] { "current public guide", "replacement guide", "" })
            {
                File.WriteAllText(file, text);
                await model.AssessAsync(_options, input, default);
                var messages = JsonNode.Parse(handler.Requests.Last().Body)!["messages"]!;
                var json = JsonNode.Parse(messages[1]!["content"]![0]!["text"]!.GetValue<string>())!;
                Assert.Equal(text.Length == 0 ? null : text, json["sessionReference"]?.GetValue<string>());
                Assert.Equal("original", json["goal"]!.GetValue<string>());
            }
            var log = File.ReadAllText(Path.Combine(dir.FullName, run + ".jsonl"));
            Assert.DoesNotContain("replacement guide", log);
            var revisions = log.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => JsonNode.Parse(s)!)
                .Where(n => n["kind"]!.ToString() == "start").Select(n => n["data"]!["referenceRevision"]?.ToString()).ToArray();
            Assert.Equal(3, revisions.Distinct().Count());
            Assert.Null(revisions[^1]);
            File.WriteAllText(file, "no\0controls");
            Assert.Equal("first", trace.Reference(input));
            File.WriteAllBytes(file, [0xff, 0xfe]);
            Assert.Equal("first", trace.Reference(input));
        }
        finally { dir.Delete(true); }
    }

    /// <summary>不能将无工具调用的成功回复当成搜索证据。</summary>
    [Fact]
    public async Task NativeSearchRequiresToolAndCitations()
    {
        var handler = new StubHandler().Json("/v1/responses", """{"output":[{"type":"message"}]}""");
        using var http = new AdvisorHttp(handler);
        var search = new GuideSearch(http, new NoProvider());
        await Assert.ThrowsAsync<NotSupportedException>(() => search.FindAsync(_options, new("quest"), default));
        handler.Json("/v1/responses", """
            {"output":[{"type":"web_search_call","status":"completed"},{"type":"message","content":[
              {"text":"Turn at the gate https://sample.example/guide","annotations":[
                {"type":"url_citation","url":"https://sample.example/guide","title":"Source"}]}]}]}
            """);
        var result = await search.FindAsync(_options, new("quest"), default);
        Assert.Equal("Source", Assert.Single(result).Title);
        Assert.Contains("web_search", Encoding.UTF8.GetString(handler.Requests.Last().Body));
    }

    /// <summary>独立搜索不带模型密钥或画面，关闭任一开关后不触网。</summary>
    [Theory]
    [InlineData(SearchProvider.Custom)]
    public async Task ExternalSearchIsExplicitAndKeyless(SearchProvider provider)
    {
        _options.Provider = provider;
        var handler = new StubHandler()
            .Json("/search", """
                {"results":[{"title":"Document","url":"https://guide.example","content":"Test source with usable details"},
                {"title":"unsafe","url":"file:///secret","content":"Local files must not be linked"}]}
                """);
        using var http = new AdvisorHttp(handler);
        var search = new GuideSearch(http);
        _options.SearchEnabled = false;
        Assert.Empty(await search.FindAsync(_options, new("quest"), default));
        _options.SearchEnabled = true;
        _options.Enabled = false;
        Assert.Empty(await search.FindAsync(_options, new("quest"), default));
        Assert.Empty(handler.Requests);
        _options.Enabled = true;
        Assert.Equal("Document", Assert.Single(await search.FindAsync(_options, new("quest"), default)).Title);
        var request = Assert.Single(handler.Requests);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.DoesNotContain("test-only", Encoding.UTF8.GetString(request.Body));
        Assert.DoesNotContain("image_url", Encoding.UTF8.GetString(request.Body));
    }

    /// <summary>网关限流必须可被工作者识别，不能制造虚假判断。</summary>
    [Fact]
    public async Task RateLimitDoesNotBecomeAssessment()
    {
        var handler = new StubHandler().Json("/v1/chat/completions", "{}", HttpStatusCode.TooManyRequests);
        using var http = new AdvisorHttp(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => new AdvisorModel(http).ProbeAsync(_options, default));
        handler.Json("/v1/chat/completions", """{"choices":[{"message":{"content":"not JSON"}}]}""");
        await Assert.ThrowsAnyAsync<JsonException>(() => new AdvisorModel(http).ProbeAsync(_options, default));
    }

    /// <summary>提示在最后一张图片之后，常规请求不发送扩展，instant 模式始终原样。</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OptionalHintIsTrailingAndReasoningOnly(bool reasoning, bool replan)
    {
        var health = new JsonObject
        {
            ["reasoning"] = reasoning, ["force_thinking_steps"] = 20, ["action_window_frames"] = 8,
            ["max_len"] = 4096, ["reasoning_history_rounds"] = 5, ["advisor_replan_v1"] = replan,
            ["advisor_text_v1"] = true,
        };
        var handler = new StubHandler().Json("/health", health.ToJsonString())
            .Json("/v1/chat/completions", """{"choices":[{"message":{"content":"x"}}],"reasoning_context":{"history":[]}}""");
        using var client = new LumineModelClient(new ModelServerSettings(), NullLogger.Instance, handler);
        var config = await client.CheckServerConfigAsync(default);
        Assert.Equal(reasoning && replan, config.Values.ContainsKey("advisor_replan_v1"));
        var request = new ModelRequest("original", [1, 2, 3], 7);
        await client.CompleteAsync(request, default);
        var original = JsonNode.Parse(handler.Requests.Last().Body)!;
        Assert.Null(original["advisor_replan"]);
        await client.CompleteAsync(request with { Hint = new("Try the door", replan) }, default);
        var modified = JsonNode.Parse(handler.Requests.Last().Body)!;
        var content = modified["messages"]![1]!["content"]!.AsArray();
        Assert.Equal(reasoning ? 2 : 1, content.Count);
        if (reasoning)
        {
            Assert.Equal("Try the door", content[1]!["text"]!.GetValue<string>());
            content.RemoveAt(1);
        }

        Assert.Equal(reasoning && replan, modified.AsObject().Remove("advisor_replan"));
        Assert.True(JsonNode.DeepEquals(original, modified));
    }
}
