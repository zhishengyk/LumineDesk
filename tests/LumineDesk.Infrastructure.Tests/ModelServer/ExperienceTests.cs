using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Infrastructure.Advisor;
using LumineDesk.Infrastructure.Storage;

namespace LumineDesk.Infrastructure.Tests.ModelServer;

/// <summary>使用真实工具协议和临时存储回放跨局记忆，不访问网络或用户目录。</summary>
public sealed class ExperienceTests : IDisposable
{
    /// <summary>每个测试独立的用户目录。</summary>
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();

    /// <summary>关闭联网搜索，确认本地经验独立可用。</summary>
    private readonly SupervisorSettings _options = new()
        { Enabled = true, BaseUrl = "https://model.example/v1", Model = "vision", ApiKey = "test-private-key" };

    /// <summary>用不同的观察和动作编号验证两类引用不会混用。</summary>
    private sealed class History(string run) : IAdvisorHistory
    {
        /// <inheritdoc />
        public HistoryIndex Index { get; } = new(run, new(1, 17, 17), new(0, null, null), new(1, 1, 1), new(0, null, null));

        /// <inheritdoc />
        public HistoryPage Read(HistoryRead request) => request.Kind switch
        {
            "observations" when request.Ids is [1] => new("observations", null, [], Observations:
                [new(1, new("", "raw evidence", "", "", "", "failed", "attempt", FrameId: 6, Run: "old"))]),
            "actions" when request.Ids is [17] => new("actions", null, [], Actions:
                [new(17, 12, 13, [new(-81, 7, 0, ["MouseLeft"]), new(-14, -2, 1, ["MouseLeft"])])]),
            _ => new(request.Kind, null, request.Ids ?? []),
        };
    }

    /// <summary>复用同一游戏，重建存储和观察工具，模拟彻底重启。</summary>
    private AdvisorTools Open(string scope = "first", string run = "live") => new(_options,
        new("game", "goal", [1], new History(run), FrameId: 30,
            Experiences: new TaskMemory(_dir.FullName).LoadExperiences("game", scope)),
        new AdvisorTrace(_dir.FullName));

    /// <summary>模拟一次模型函数调用，读取返回给模型的工具正文。</summary>
    private static async Task<JsonNode> Call(AdvisorTools tools, string name, object args)
    {
        var calls = new JsonArray(new JsonObject { ["id"] = "call", ["function"] = new JsonObject
            { ["name"] = name, ["arguments"] = JsonSerializer.Serialize(args) } });
        var messages = new List<object>();
        Assert.Null(await tools.RespondAsync(calls, messages, default));
        return JsonNode.Parse(JsonSerializer.SerializeToNode(messages)![1]!["content"]!.GetValue<string>())!;
    }

    /// <summary>候选项操作仅用作测试数据，包含别名、失败记录及一次真实批次的编号。</summary>
    private static object Lesson(string title = "横排列表") => new
    {
        title, context = "边缘图标被截断", experience = "按住按钮横向拖动", verification = "核对新选项",
        aliases = new[] { "往左滑", "Swipe left" }, actionIds = new[] { 17 }, observationIds = new[] { 1 },
    };

    /// <summary>真实模型请求只带经验数量和工具定义，编辑留给工作者提交，不能自动变成游戏输入。</summary>
    [Fact]
    public async Task ModelOnlyReceivesSelectedMemoriesAndReturnsEditsSeparately()
    {
        var saved = Open();
        await Call(saved, "memory_save", Lesson("private-sample-title"));
        var context = new ExperienceContext("sample", saved.ExperienceChanges!);
        const string path = "/v1/chat/completions";
        var handler = new StubHandler();
        handler.Json(path, """{"choices":[{"message":{"tool_calls":[{"id":"1","function":{"name":"memory_update","arguments":"{\"id\":1,\"context\":\"changed\"}"}}]}}]}""",
            configure: _ => handler.Json(path, """{"choices":[{"message":{"tool_calls":[{"id":"2","function":{"name":"record_observation","arguments":"{}"}}]}}]}"""));
        using var http = new AdvisorHttp(handler);
        var report = await new AdvisorModel(http).AssessAsync(_options, new("game", "goal", [1],
            new History("current"), FrameId: 35, Experiences: context), default);
        var request = JsonNode.Parse(handler.Requests.First().Body)!;
        var names = request["tools"]!.AsArray().Select(t => t!["function"]!["name"]!.ToString()).ToArray();
        Assert.Equal(4, names.Count(n => n.StartsWith("memory_", StringComparison.Ordinal)));
        Assert.DoesNotContain("web_search", names);
        Assert.DoesNotContain("private-sample-title", request.ToJsonString());
        Assert.Empty(report.Hint);
        Assert.Equal("changed", Assert.Single(report.ExperienceChanges!.Entries).Context);
        Assert.Equal("边缘图标被截断", Assert.Single(context.Book.Entries).Context);
        Assert.Equal(0, Open().ExperienceCount);
    }

    /// <summary>同轮可查，提交前磁盘不可见。跨任务有来源标记，按游戏隔离。</summary>
    [Fact]
    public async Task SearchAfterRestartUsesAliasesAndVerifiedEvidence()
    {
        var tools = Open();
        Assert.Equal("staged", (await Call(tools, "memory_save", Lesson()))["status"]!.ToString());
        Assert.Equal(0, Open().ExperienceCount);
        var item = (await Call(tools, "memory_search", new { id = 1 }))["results"]![0]!;
        Assert.True(item["evidence"]![0]!["sameRun"]!.GetValue<bool>());
        var storage = new TaskMemory(_dir.FullName);
        storage.SaveExperiences("game", tools.ExperienceChanges!, default);
        Assert.Empty(storage.LoadExperiences("other", "first").Book.Entries);
        var restarted = Open("other goal and model", "new");
        var catalog = await Call(restarted, "memory_search", new { });
        Assert.Equal(2, catalog["results"]![0]!.AsObject().Count);
        foreach (var query in new[] { "往左滑", "ＳＷＩＰＥ LEFT", "图标截断了", "横向 拖动", "核对新选项" })
        {
            var hit = (await Call(restarted, "memory_search", new { query }))["results"]![0]!;
            Assert.Equal("横排列表", hit["title"]!.ToString());
            var evidence = hit["evidence"]!.AsArray();
            Assert.All(evidence, e => Assert.False(e!["sameHistory"]!.GetValue<bool>()));
            Assert.False(evidence[0]!["sameRun"]!.GetValue<bool>());
            Assert.Equal(30, evidence[0]!["frameId"]!.GetValue<int>());
            Assert.Equal("failed", evidence[1]!["outcome"]!.ToString());
            var action = evidence[2]!["action"]!;
            Assert.Equal(-95, action["dx"]!.GetValue<int>());
            Assert.Equal(5, action["dy"]!.GetValue<int>());
            Assert.Equal(1, action["wheel"]!.GetValue<int>());
            Assert.Equal("MouseLeft", Assert.Single(action["keys"]!.AsArray())!.ToString());
        }
        Assert.Null(restarted.ExperienceChanges);
        var trace = string.Join("", _dir.GetFiles("*.jsonl").Select(f => File.ReadAllText(f.FullName)));
        Assert.DoesNotContain("横排列表", trace);
        Assert.DoesNotContain("往左滑", trace);
        var disk = File.ReadAllText(Assert.Single(_dir.GetFiles("*.json", SearchOption.AllDirectories)).FullName);
        Assert.DoesNotContain("raw evidence", disk);
        Assert.DoesNotContain("first", disk);
    }

    /// <summary>修订保留未指定的字段和证据，删除后重启不能再查回，普通历史仍存在。</summary>
    [Fact]
    public async Task UpdatesAndDeletesPersistWithoutReusingIds()
    {
        var storage = new TaskMemory(_dir.FullName);
        storage.Append("first", 1, new("", "keep", "", "", "", "unknown", "progress"), default);
        var initial = Open();
        await Call(initial, "memory_save", Lesson());
        storage.SaveExperiences("game", initial.ExperienceChanges!, default);
        var edit = Open(run: "another");
        await Call(edit, "memory_update", new { id = 1, verification = "检查可见项是否改变", aliases = Array.Empty<string>() });
        storage.SaveExperiences("game", edit.ExperienceChanges!, default);
        var entry = Assert.Single(storage.LoadExperiences("game", "first").Book.Entries);
        Assert.Equal("检查可见项是否改变", entry.Verification);
        Assert.Equal("按住按钮横向拖动", entry.Experience);
        Assert.Empty(entry.Aliases);
        Assert.Equal(4, entry.Evidence.Length);
        var forget = Open();
        await Call(forget, "memory_delete", new { id = 1 });
        storage.SaveExperiences("game", forget.ExperienceChanges!, default);
        var fresh = Open();
        Assert.Equal(0, fresh.ExperienceCount);
        Assert.Empty((await Call(fresh, "memory_search", new { id = 1 }))["results"]!.AsArray());
        Assert.Equal(2, (await Call(fresh, "memory_save", Lesson()))["id"]!.GetValue<int>());
        Assert.Equal("keep", Assert.Single(storage.Load("first")).Evidence);
    }

    /// <summary>同一轮多次编辑只推进一次版本。读取全部或分页由模型决定。</summary>
    [Fact]
    public async Task ModelControlsResultCountAndPaging()
    {
        var tools = Open();
        for (var i = 1; i <= 10; i++) await Call(tools, "memory_save", Lesson($"item {i}"));
        Assert.Equal(1, tools.ExperienceChanges!.Revision);
        var all = await Call(tools, "memory_search", new { query = "往左滑" });
        Assert.Equal(10, all["results"]!.AsArray().Count);
        var page = await Call(tools, "memory_search", new { offset = 2, count = 3 });
        Assert.Equal(3, page["results"]!.AsArray().Count);
        Assert.Equal(8, page["results"]![0]!["id"]!.GetValue<int>());
    }

    /// <summary>不存在的引用、伪造字段、密钥或重复标题都不能改变有效草稿。</summary>
    [Fact]
    public async Task InvalidEditsAreRejectedAtomically()
    {
        var tools = Open();
        await Call(tools, "memory_save", Lesson());
        var saved = tools.ExperienceChanges;
        await Call(tools, "memory_save", Lesson());
        await Call(tools, "memory_update", new { id = 1, title = "bad", actionIds = new[] { 1 } });
        await Call(tools, "memory_update", new { id = 1, observationIds = new[] { 17 } });
        await Call(tools, "memory_update", new { id = 1, experience = _options.ApiKey });
        await Call(tools, "memory_update", new { id = 1, evidence = "fake" });
        await Call(tools, "memory_delete", new { id = 2 });
        Assert.Same(saved, tools.ExperienceChanges);
    }

    /// <summary>取消、过期版本和损坏文件不能覆盖原有存储。</summary>
    [Fact]
    public async Task CancelConflictAndCorruptionPreserveExistingFile()
    {
        var storage = new TaskMemory(_dir.FullName);
        var tools = Open();
        await Call(tools, "memory_save", Lesson());
        var book = tools.ExperienceChanges!;
        storage.SaveExperiences("game", book, default);
        Assert.Throws<InvalidOperationException>(() => storage.SaveExperiences("game", book, default));
        Assert.Throws<OperationCanceledException>(() => storage.SaveExperiences("game", book with { Revision = 2 }, new(true)));
        Assert.Equal(1, storage.LoadExperiences("game", "other").Book.Revision);
        var file = Assert.Single(_dir.GetFiles("*.json", SearchOption.AllDirectories)).FullName;
        File.WriteAllText(file, "{}");
        Assert.Throws<InvalidDataException>(() => storage.LoadExperiences("game", "first"));
        Assert.Throws<InvalidDataException>(() => storage.SaveExperiences("game", book, default));
        Assert.Equal("{}", File.ReadAllText(file));
    }

    /// <inheritdoc />
    public void Dispose() => _dir.Delete(true);
}
