using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Infrastructure.Advisor;

namespace LumineDesk.Infrastructure.Tests.ModelServer;

/// <summary>所有网络和插件均由内存替身接管。</summary>
public sealed class GuideToolTests
{
    /// <summary>页面开头大量标签不能挤掉正文。只从最终显示文字切片，纯文本不经 HTML 处理。</summary>
    [Fact]
    public void LongHtmlIsPagedAfterTextExtraction()
    {
        var html = "<html><head><title>old</title></head><body><div data-name='a>b' class='" +
            new string('x', 90000) + "'><svg><title>ignore</title></svg>" +
            "<p>步骤<b>一</b>&amp;二</p><script>ignore</script><p>继续</p></div></body></html>";
        Assert.Equal("步骤一&二\n继续", PageText.Read(html, true, 0, null));
        Assert.Equal("一&二", PageText.Read(html, true, 2, 3));
        Assert.Equal("继续", PageText.Read(html, true, 6, int.MaxValue));
        Assert.Empty(PageText.Read(html, true, int.MaxValue, null));
        Assert.Equal("A <B> &amp;", PageText.Read("A <B> &amp;", false, 0, null));
        Assert.Throws<InvalidOperationException>(() => PageText.Read("<html><body></body></html>", true, 0, null));
    }

    /// <summary>公开的测试配置。</summary>
    private readonly SupervisorSettings _settings = new()
    {
        Enabled = true, SearchEnabled = true, BaseUrl = "https://model.example/v1", Model = "test",
        SearchUrl = "https://custom.example/search", ApiKey = "local-only",
    };

    /// <summary>可根据模型要求返回任意长度的标题、摘录、正文。</summary>
    private sealed class Plugin : IFreeResearch
    {
        /// <summary>收到的查询和正文请求。</summary>
        internal readonly List<GuideRequest> Queries = [];
        /// <summary>每次正文的来源和读取范围。</summary>
        internal readonly List<(string, int, int?)> Pages = [];
        /// <summary>用于验证未选择的插图不会被加载。</summary>
        internal int ImageReads;

        /// <summary>模拟插件的检索额度耗尽，仍允许正常读取文章。</summary>
        internal bool SearchUnavailable;

        /// <inheritdoc />
        public Task<GuideEngine[]> EnginesAsync(CancellationToken token) => Task.FromResult<GuideEngine[]>(
            [new("test-engine", "keyless", true, []), new("other", "setup", false, ["TEST_INSTANCE"])]);

        /// <inheritdoc />
        public Task<GuideSource[]> SearchAsync(GuideRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Queries.Add(request);
            if (SearchUnavailable) throw new InvalidOperationException("Unavailable");
            return Task.FromResult(Enumerable.Range(1, request.Count ?? 11)
                .Select(i => new GuideSource(new string('T', 150), $"https://guide.example/{i}",
                    new string('s', 3000) + "end-of-result")).ToArray());
        }

        /// <inheritdoc />
        public Task<string> FetchAsync(string url, int offset, int? length, CancellationToken token)
        {
            Pages.Add((url, offset, length));
            return Task.FromResult("source-page-text");
        }

        /// <inheritdoc />
        public async Task<GuidePage> ReadPageAsync(string url, int offset, int? length, CancellationToken token) =>
            new(await FetchAsync(url, offset, length, token), [new("route map", ct =>
            {
                ct.ThrowIfCancellationRequested();
                ImageReads++;
                return Task.FromResult(new GuideImage("image/webp", [1, 2, 3]));
            })]);
    }

    /// <summary>助手可先发现来源，再要求特定检索。明确选源不会请求原生网关或静默改用缓存。</summary>
    [Fact]
    public async Task ExplicitEnginesStayWithinSelection()
    {
        const string chat = "/v1/chat/completions";
        var transport = new StubHandler();
        var plugin = new Plugin();
        using var http = new AdvisorHttp(transport);
        var service = new GuideSearch(http, plugin);
        var input = new AdvisorInput("game", "goal", [1], Search: service);
        transport.Json(chat, Call("list_search_engines", new { }),
            configure: _ => transport.Json(chat, Call("web_search", new { query = "route", engines = new[] { "test-engine" }, count = 1 }),
            configure: _ => transport.Json(chat, Call("send_to_lumine", new { message = "continue" }))));
        var result = await new AdvisorModel(http).AssessAsync(_settings, input, default);
        Assert.Equal(3, transport.Requests.Count);
        Assert.Contains("test-engine", JsonNode.Parse(transport.Requests[1].Body)!.ToString());
        Assert.Equal("test-engine", Assert.Single(Assert.Single(plugin.Queries).Engines!));
        Assert.Equal(1, result.SearchCount);
        Assert.Single(result.Sources!);
        Assert.False(GuideSearch.IsPublicQuery(new("query", Engines: ["http://example.org"])));
        Assert.False(GuideSearch.IsPublicQuery(new("query", Engines: [])));
        _settings.Provider = SearchProvider.Custom;
        Assert.Empty(await service.EnginesAsync(_settings, default));
        await Assert.ThrowsAsync<ArgumentException>(() => service.FindAsync(_settings, new("route", Engines: ["test-engine"]), default));
        _settings.Provider = SearchProvider.FreeResearch;
        _settings.SearchEnabled = false;
        Assert.Empty(await service.EnginesAsync(_settings, default));
        Assert.Empty(await service.FindAsync(_settings, new("route", Engines: ["test-engine"]), default));
        Assert.Single(plugin.Queries);
    }

    /// <summary>检索、读图、引用完整经过助手工具链，资料变更或缺失时不访问网络搜索。</summary>
    [Fact]
    public async Task LocalLibraryKeepsSearchOfflineAndLetsModelSelectPicture()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var library = new GuideLibrary(folder.FullName);
            var path = Path.Combine(folder.FullName, "game_cn.json");
            var photo = new GuideLibrary.Illustration("second view", new("image/jpeg", [255,216,255,1]));
            var entry = new GuideLibrary.Entry("arch", "石拱门", ["找到拱门"], "沿河岸走",
                "https://guide.example/arch", [photo]);
            File.WriteAllText(path, JsonSerializer.Serialize(new[] { entry with { Id = "a", Steps = ["沿河探索"] }, entry }));
            var catalog = library.Open("game_cn");
            Assert.Equal("ready", catalog.Status);
            Assert.Equal(2, catalog.Find("", null, null).Length);
            Assert.Equal(entry.Id, Assert.Single(catalog.Find("石拱门", "找到拱门", 1)).Id);
            Assert.Single(catalog.Find("现在需要找到拱门了", null, null));
            Assert.Empty(catalog.Find("unknown", null, null));
            Assert.Empty(library.Open("../game_cn").Entries);
            Assert.Equal("missing", library.Open("game_en").Status);
            const string chat = "/v1/chat/completions";
            var transport = new StubHandler();
            var plugin = new Plugin();
            using var http = new AdvisorHttp(transport);
            var service = new GuideSearch(http, plugin);
            _settings.Provider = SearchProvider.Library;
            var input = new AdvisorInput("game_cn", "goal", [1], Search: service);
            transport.Json(chat, Call("guide_search", new { stepText = "找到拱门", count = 1 }),
                configure: _ => transport.Json(chat, Call("guide_read", new { id = entry.Id, imageId = 1 }),
                configure: _ => transport.Json(chat, Call("send_to_lumine", new { message = "continue",
                    sourceIds = new[] { 1 }, sourceEvidence = new[] { new { sourceId = 1, quote = "河岸" } } }))));
            var result = await new AdvisorModel(http, new(folder.FullName), library).AssessAsync(_settings, input, default);
            Assert.Equal(2, result.SearchCount);
            Assert.True(Assert.Single(result.Citations!).QuoteFound);
            Assert.Equal(1, result.Lookup?.TitleOrSnippetMatches);
            Assert.Equal(3, transport.Requests.Count);
            var request = JsonNode.Parse(transport.Requests[0].Body)!.ToString();
            Assert.Contains("guide_search", request);
            Assert.DoesNotContain("web_search", request);
            Assert.DoesNotContain("web_fetch", request);
            Assert.DoesNotContain("list_search_engines", request);
            Assert.DoesNotContain("second view", request);
            Assert.DoesNotContain("/9j/AQ==", JsonNode.Parse(transport.Requests[1].Body)!.ToString());
            Assert.Contains("/9j/AQ==", JsonNode.Parse(transport.Requests[2].Body)!.ToString());
            Assert.DoesNotContain("/9j/AQ==", File.ReadAllText(Assert.Single(folder.GetFiles("*.jsonl")).FullName));
            Assert.Empty(await service.FindAsync(_settings, new("test"), default));
            Assert.Empty(plugin.Queries);
            Assert.Empty(plugin.Pages);
            File.WriteAllText(path, JsonSerializer.Serialize(new[] { entry, entry }));
            Assert.Equal("invalid", library.Open(input.Game).Status);
            File.WriteAllText(path, "[");
            Assert.Equal("invalid", library.Open(input.Game).Status);
            File.Delete(path);
            Assert.Equal("missing", library.Open(input.Game).Status);
            _settings.SearchEnabled = false;
            var disabled = new AdvisorTools(_settings, input, library: library);
            Assert.False(disabled.CanSearch);
            Assert.DoesNotContain("guide_search", JsonSerializer.Serialize(disabled.Schemas()));
        }
        finally { folder.Delete(true); }
    }

    /// <summary>只复用主动查过的唯一步骤。换任务、改库、关闭记忆或只近似匹配时不附带原文。</summary>
    [Fact]
    public async Task LocalEntryRecallFollowsOnlyExactModelLookups()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "game.json");
            var entry = new GuideLibrary.Entry("bridge", "River", ["前往石拱桥"], "Follow the river", "https://guide.example/x");
            File.WriteAllText(path, JsonSerializer.Serialize(new[] { entry }));
            var library = new GuideLibrary(folder.FullName);
            _settings.Provider = SearchProvider.Library;
            var input = new AdvisorInput("game", "goal", [1], TrackedTask: "旅途：前往石拱桥");
            // 直接通过工具白名单查询，避免模型或测试代码绕开实际返回路径。
            async Task<GuideLookup> Lookup(string stepText, bool remember = true)
            {
                var tools = new AdvisorTools(_settings, input, library: library);
                var arguments = JsonSerializer.Serialize(new { stepText, remember, count = 1 });
                var call = JsonSerializer.SerializeToNode(new { id = "tool", function = new { name = "guide_search", arguments } });
                var messages = new List<object>();
                Assert.Null(await tools.RespondAsync(new JsonArray(call), messages, default));
                var message = JsonSerializer.SerializeToNode(messages)![1]!["content"]!.GetValue<string>();
                var hit = JsonNode.Parse(message)!["results"]![0]!;
                if (stepText != entry.Steps[0])
                {
                    Assert.False(hit["exactStep"]!.GetValue<bool>());
                    Assert.Equal(entry.Steps[0], hit["similarStep"]!.GetValue<string>());
                }
                return tools.Finish(new()).Lookup!;
            }
            Assert.Null((await Lookup("前往石供桥")).LibraryEntryId);
            Assert.Null((await Lookup(entry.Steps[0], false)).LibraryEntryId);
            var lookup = await Lookup(entry.Steps[0]);
            Assert.Equal(entry.Id, lookup.LibraryEntryId);
            input = input with { LastStepSearch = lookup };
            var next = new AdvisorTools(_settings, input, library: library);
            var content = new List<object>();
            next.Prefetch(content);
            Assert.Contains(entry.Text, JsonSerializer.Serialize(content));
            Assert.Equal("Library", Assert.Single(next.Finish(new()).Sources!).Via);
            Assert.Equal(0, next.Finish(new()).SearchCount);
            content.Clear();
            new AdvisorTools(_settings, input with { TrackedTask = "抵达北岸" }, library: library).Prefetch(content);
            Assert.Empty(content);
            File.WriteAllText(path, JsonSerializer.Serialize(new[] { entry, entry with { Id = "other" } }));
            Assert.Null((await Lookup(entry.Steps[0])).LibraryEntryId);
            new AdvisorTools(_settings, input, library: library).Prefetch(content);
            Assert.Empty(content);
        }
        finally { folder.Delete(true); }
    }

    /// <summary>查到界面通知时仍然报告零命中。助手可按需查看精简目录或明确关闭目录。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalMissCanOfferUncitedCatalog(bool catalogOnMiss)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var entry = new GuideLibrary.Entry("bridge", "River", ["Cross the bridge"],
                "Walk downstream", "https://guide.example/x");
            File.WriteAllText(Path.Combine(folder.FullName, "game.json"), JsonSerializer.Serialize(new[]
            {
                entry, entry with { Id = "trail", Title = "Path" },
            }));
            _settings.Provider = SearchProvider.Library;
            var tools = new AdvisorTools(_settings, new("game", "goal", [1]), library: new(folder.FullName));
            var arguments = JsonSerializer.Serialize(new { stepText = "Game saved", count = 1, catalogOnMiss });
            var call = JsonSerializer.SerializeToNode(new { id = "t", function = new { name = "guide_search", arguments } });
            var messages = new List<object>();
            Assert.Null(await tools.RespondAsync(new JsonArray(call), messages, default));
            var message = JsonSerializer.SerializeToNode(messages)![1]!["content"]!.GetValue<string>();
            var answer = JsonNode.Parse(message)!;
            Assert.Equal("no_match", answer["status"]!.ToString());
            Assert.Empty(answer["results"]!.AsArray());
            Assert.DoesNotContain(entry.Text, message);
            if (catalogOnMiss) Assert.Equal(entry.Id, Assert.Single(answer["catalog"]!.AsArray())!["id"]!.ToString());
            else Assert.Null(answer["catalog"]);
            var result = tools.Finish(new());
            Assert.Empty(result.Sources!);
            Assert.Equal(0, result.Lookup!.Returned);
            Assert.Null(result.Lookup.LibraryEntryId);
        }
        finally { folder.Delete(true); }
    }

    /// <summary>工作记录仅返回给助手。普通观察、工具提交及回执计数都不向游戏模型追加记录正文。</summary>
    [Fact]
    public async Task AssistantMemoryStaysOutOfTheGameHint()
    {
        const string chat = "/v1/chat/completions";
        var handler = new StubHandler();
        handler.Json(chat, Call("send_to_lumine", new { message = "Walk", stepMemory = "East blocked" }));
        using var http = new AdvisorHttp(handler);
        var input = new AdvisorInput("game", "goal", [1], TrackedTask: "Gate", StepMemory: "West blocked", StepDeliveries: 6);
        var result = await new AdvisorModel(http).AssessAsync(_settings, input, default);
        var request = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
        var data = JsonNode.Parse(request["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal("West blocked", data["stepMemory"]!.GetValue<string>());
        Assert.Equal(6, data["stepDeliveries"]!.GetValue<int>());
        Assert.Contains("\"stepMemory\"", request["tools"]!.ToJsonString());
        Assert.Equal("East blocked", result.StepMemory);
        Assert.Equal("Walk", result.Hint);
        var note = new AdvisorTools(_settings, input).Finish(new() { ["stepMemory"] = "Check north" });
        Assert.Equal("Check north", note.StepMemory);
        Assert.Empty(note.Hint);
    }

    /// <summary>两种交接方式都允许助手维护跨步骤记录。日志不保存内容，游戏模型仅收到显式建议。</summary>
    [Theory]
    [InlineData("record_observation", "")]
    [InlineData("send_to_lumine", "Walk")]
    public async Task AssistantSessionNotesStayOutOfHintsAndTrace(string tool, string hint)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var handler = new StubHandler().Json("/v1/chat/completions", Call(tool,
                new { message = "Walk", sessionMemory = "Side entrance" }));
            using var http = new AdvisorHttp(handler);
            var input = new AdvisorInput("game", "goal", [1], SessionMemory: "Old bridge");
            var response = await new AdvisorModel(http, new AdvisorTrace(directory.FullName)).AssessAsync(_settings, input, default);
            var request = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
            var data = JsonNode.Parse(request["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal("Old bridge", data["sessionMemory"]!.GetValue<string>());
            var schema = request["tools"]!.AsArray().Single(t => t!["function"]!["name"]!.ToString() == tool);
            Assert.NotNull(schema!["function"]!["parameters"]!["properties"]!["sessionMemory"]);
            Assert.Equal("Side entrance", response.SessionMemory);
            Assert.Null(response.StepMemory);
            Assert.Equal(hint, response.Hint);
            var log = File.ReadAllText(Assert.Single(directory.GetFiles("*.jsonl")).FullName);
            Assert.Contains("\"hasSessionMemory\":true", log);
            Assert.DoesNotContain("Old bridge", log);
            Assert.DoesNotContain("Side entrance", log);
        }
        finally { directory.Delete(true); }
    }

    /// <summary>计划和发送分开记录。只有上轮未交接时才提示，绝不自动产生消息。</summary>
    [Fact]
    public void BlockedPlanFeedbackFollowsDeliveryReceipt()
    {
        var plan = new ProgressNote("target", "wall", "turn", "", "", "unknown", "blocked", TurnId: "a");
        var input = new AdvisorInput("game", "goal", [1], PreviousObservation: plan);
        var tools = new AdvisorTools(_settings, input);
        Assert.Contains("上轮计划未交给", tools.Review);
        Assert.Empty(tools.Finish(new()).Hint);
        var delivery = plan with { State = "attempt", Attempt = "turn" };
        Assert.DoesNotContain("上轮计划未交给", new AdvisorTools(_settings, input with { LastDelivery = delivery }).Review);
        Assert.DoesNotContain("上轮计划未交给", new AdvisorTools(_settings, input with { CanAppend = false }).Review);
    }

    /// <summary>缓存里大量同游戏泛化结果不能淹没特有章节名，给定步骤原文时优先匹配步骤。</summary>
    [Fact]
    public void SavedGuideRankingRewardsDistinctTitlesAndExactSteps()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var trace = new AdvisorTrace(folder.FullName);
            var run = Guid.NewGuid();
            var results = Enumerable.Range(0, 40).Select(i => new GuideSource(i == 39 ? "Game Moon" : "Game",
                $"https://guide.example/{i}", i == 5 ? "cross bridge" : "quest route", "FreeResearch")).ToArray();
            trace.Append(run.ToString("N"), "turn", 1, "search_results", new { results }, null);
            Assert.Equal(results[39].Url, trace.FindSaved([run], new("Game quest route Moon"), null, default)[0].Url);
            Assert.Equal(results[5].Url, Assert.Single(trace.FindSaved([run], new("Game Moon", 1), "cross bridge", default)).Url);
        }
        finally { folder.Delete(true); }
    }

    /// <summary>按需或在插件故障后复用同一任务的公开资料，使用新的本轮编号读原页。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReuseGuidesWithinScope(bool savedOnly)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var run = Guid.NewGuid();
            var trace = new AdvisorTrace(folder.FullName);
            var name = run.ToString("N");
            var chosen = new GuideSource("关卡 地图", "https://guide.example/guide", "看图", "FreeResearch");
            trace.Append(name, "turn", 1, "search_results", new { results = new[] {
                chosen with { Title = "关卡", Url = "https://guide.example/other" },
                chosen with { Url = "http://127.0.0.1/" }, chosen with { Url = "https://private.example/", Via = "Custom" },
                chosen with { Url = "https://copy.example/", Via = "FreeResearchCache" }, chosen, chosen,
            } }, null);
            File.AppendAllText(Path.Combine(folder.FullName, name + ".jsonl"), "{\"kind\":\"search_results\",");
            Assert.Empty(trace.FindSaved([Guid.NewGuid()], new("关卡"), null, default));
            Assert.Empty(trace.FindSaved([run], new("other"), null, default));
            Assert.Equal(2, trace.FindSaved([run], new("关卡"), null, default).Length);
            Assert.Throws<OperationCanceledException>(() =>
                trace.FindSaved([run], new("关卡"), null, new CancellationToken(true)));
            var plugin = new Plugin { SearchUnavailable = true };
            const string chat = "/v1/chat/completions";
            var transport = new StubHandler();
            _settings.Provider = SearchProvider.FreeResearch;
            using var http = new AdvisorHttp(transport);
            var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http, plugin), GuideRuns: [run]);
            transport.Json(chat, Call("web_search", new { query = "关卡 地图", count = 1, savedOnly }),
                configure: _ => transport.Json(chat, Call("web_fetch", new { sourceId = 1 }),
                configure: _ => transport.Json(chat, Call("send_to_lumine", new { message = "continue", sourceIds = new[] { 1 } }))));
            var result = await new AdvisorModel(http, trace).AssessAsync(_settings, input, default);
            Assert.Equal(savedOnly ? 0 : 1, plugin.Queries.Count);
            Assert.Equal(chosen.Url, Assert.Single(plugin.Pages).Item1);
            Assert.Equal(chosen.Url, Assert.Single(result.Citations!).Url);
            Assert.Equal("FreeResearchCache", Assert.Single(result.Sources!).Via);
        }
        finally { folder.Delete(true); }
    }

    /// <summary>在分页前区分仅有占位提示的网页和正文中正常出现的相同词句。</summary>
    [Fact]
    public void StaticLoadingShellIsNotAnArticle()
    {
        Assert.Throws<PlaceholderPageException>(() =>
            PageText.Read("<head><title>A</title></head><div>Loading...</div><script>ready()</script>", true, 0, 4));
        Assert.Throws<PlaceholderPageException>(() => PageText.Read("<main>加载中…</main>", true, 0, null));
        Assert.Equal("Loading...", PageText.Read("<main>Loading... then go</main>", true, 0, 10));
        Assert.Equal("Loading...", PageText.Read("Loading...", false, 0, null));
    }

    /// <summary>提取说明和懒加载地址，不改变可见正文及偏移，也不暴露隐藏图片。</summary>
    [Fact]
    public void PageImagesDoNotAffectTextPaging()
    {
        const string html = """
            <head><img src="hidden"></head><p>Start<img alt="A &amp; B" data-src='/map?a=1&amp;b=2' src="blank">end</p>
            <script>let img = '<img src="secret">'</script><img src=/b.png title='B'>
            """;
        var found = new List<(string, string)>();
        Assert.Equal("end", PageText.Read(html, true, 5, 3, (src, alt) => found.Add((src, alt))));
        Assert.Equal([("/map?a=1&b=2", "A & B"), ("/b.png", "B")], found);
        Assert.False(FreeResearch.ValidImage(new("image/jpeg", "<html>"u8.ToArray())));
        Assert.False(FreeResearch.ValidImage(new("image/png", "RIFF1234WEBP"u8.ToArray())));
        Assert.True(FreeResearch.ValidImage(new("image/webp", "RIFF1234WEBP"u8.ToArray())));
    }

    /// <summary>按同轮来源和编号选图，拦截错页和越界编号。配图先于刷新后的游戏画面。</summary>
    [Fact]
    public async Task GuideFiguresAreOnDemandAndBoundToTheirSource()
    {
        const string chat = "/v1/chat/completions";
        var plugin = new Plugin();
        var transport = new StubHandler();
        _settings.Provider = SearchProvider.FreeResearch;
        using var http = new AdvisorHttp(transport);
        var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http, plugin),
            Refresh: _ => Task.FromResult(new AdvisorView([4], 99, 2, new BriefNotice())));
        var turns = new Queue<string>([
            Call("web_search", new { query = "route" }),
            Call("web_fetch", new { sourceId = 1 }),
            Call("web_fetch", new { sourceId = 2, imageId = 1 }),
            Call("web_fetch", new { sourceId = 1, imageId = 2 }),
            Call("web_fetch", new { sourceId = 1, imageId = 1 }),
            Call("send_to_lumine", new { message = "Continue" }),
        ]);
        void Route()
        {
            if (turns.TryDequeue(out var json)) transport.Json(chat, json, configure: _ => Route());
        }
        Route();
        var result = await new AdvisorModel(http).AssessAsync(_settings, input, default);
        Assert.Equal(3, result.SearchCount);
        Assert.Equal(1, plugin.ImageReads);
        Assert.Equal("route map", result.GuideReference!.Caption);
        Assert.Single(plugin.Pages);
        var messages = JsonNode.Parse(transport.Requests.Last().Body)!["messages"]!.AsArray();
        Assert.Contains("route map", messages.ToString());
        var content = messages.Last()!["content"]!.AsArray();
        Assert.Contains("Public guide image", content[0]!["text"]!.ToString());
        Assert.Equal("data:image/webp;base64,AQID", content[1]!["image_url"]!["url"]!.ToString());
        Assert.Equal("data:image/jpeg;base64,BA==", content.Last()!["image_url"]!["url"]!.ToString());
    }

    /// <summary>助手保留的参考图排在游戏画面前，不再次访问来源。允许主动清除，停用搜索后不传递。</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task GuideReferencePrecedesFreshFrameAndCanBeCleared(bool enabled, bool forget)
    {
        const string chat = "/v1/chat/completions";
        const string answer = """{"choices":[{"message":{"content":"{\"state\":\"waiting\"}"}}]}""";
        var transport = new StubHandler();
        _settings.SearchEnabled = enabled;
        if (forget)
            transport.Json(chat, Call("forget_guide_image", new { }), configure: _ => transport.Json(chat, answer));
        else
            transport.Json(chat, answer);
        using var http = new AdvisorHttp(transport);
        var reference = new GuideReference("article", "map", new("image/webp", [1, 2, 3]));
        var input = new AdvisorInput("game", "goal", [4], Search: new GuideSearch(http), GuideReference: reference);
        var result = await new AdvisorModel(http).AssessAsync(_settings, input, default);
        var content = JsonNode.Parse(transport.Requests.First().Body)!["messages"]![1]!["content"]!.AsArray();
        Assert.Equal(enabled, content.ToString().Contains("data:image/webp;base64,AQID", StringComparison.Ordinal));
        Assert.Equal("data:image/jpeg;base64,BA==", content.Last()!["image_url"]!["url"]!.ToString());
        Assert.Equal(enabled && !forget ? reference : null, result.GuideReference);
        Assert.Equal(0, result.SearchCount);
    }

    /// <summary>模拟助手接口的函数调用回复。</summary>
    private static string Call(string name, object data) => JsonSerializer.Serialize(new
    {
        choices = new[] { new { message = new { tool_calls = new[] { new
        {
            id = "call-" + Guid.NewGuid(), type = "function",
            function = new { name, arguments = JsonSerializer.Serialize(data) },
        } } } } },
    });

    /// <summary>原生渠道必须实际检索并提供可用链接，否则本轮回退。</summary>
    [Theory]
    [InlineData(400, "{}")]
    [InlineData(200, "not JSON")]
    [InlineData(200, "{\"output\":[{\"type\":\"message\"}]}")]
    [InlineData(200, "{\"output\":[{\"type\":\"web_search_call\",\"status\":\"completed\"}]}")]
    public async Task AutoFallsBackWithoutChangingTheRequestedSize(int status, string body)
    {
        var plugin = new Plugin();
        var transport = new StubHandler().Json("/v1/responses", body, (HttpStatusCode)status);
        using var http = new AdvisorHttp(transport);
        var search = new GuideSearch(http, plugin);
        var request = new GuideRequest("Which game chapter has this dialogue?", 17, Depth: 4);
        var sources = await search.FindAsync(_settings, request, default);
        Assert.Single(transport.Requests);
        Assert.Equal(request, Assert.Single(plugin.Queries));
        Assert.Equal(17, sources.Length);
        Assert.Equal(150, sources[^1].Title.Length);
        Assert.EndsWith("end-of-result", sources[^1].Snippet);
        Assert.Equal("FreeResearch", sources[0].Via);
    }

    /// <summary>可直接调用插件。取消、关闭或私有参数都不能触发回退。</summary>
    [Fact]
    public async Task DirectModeDisabledAndCancellationRespectBoundaries()
    {
        var plugin = new Plugin();
        var transport = new StubHandler();
        using var http = new AdvisorHttp(transport);
        var search = new GuideSearch(http, plugin);
        _settings.Provider = SearchProvider.FreeResearch;
        Assert.Equal(11, (await search.FindAsync(_settings, new("public"), default)).Length);
        Assert.Null(Assert.Single(plugin.Queries).Count);
        _settings.Provider = SearchProvider.Auto;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            search.FindAsync(_settings, new("public"), new CancellationToken(true)));
        _settings.SearchEnabled = false;
        Assert.Empty(await search.FindAsync(_settings, new("private"), default));
        Assert.Empty(transport.Requests);
        Assert.Single(plugin.Queries);
    }

    /// <summary>检索词及排序目标均不可携带标识符和凭据。</summary>
    [Theory]
    [InlineData("UID 123456789")]
    [InlineData("https://private.example/")]
    [InlineData("player@example.com")]
    [InlineData("token example")]
    public void PrivateTermsAreRejected(string value)
    {
        Assert.False(GuideSearch.IsPublicQuery(new(value)));
        Assert.False(GuideSearch.IsPublicQuery(new("quest", Objective: value)));
    }

    /// <summary>自定义服务可翻页，只传递用户配置的请求，不走网关或插件。</summary>
    [Fact]
    public async Task CustomUsesOnlyConfiguredServiceAndPages()
    {
        var plugin = new Plugin();
        var transport = new StubHandler();
        transport.Json("/search", """[{"title":"A","url":"https://a.example","content":"one"}]""",
            configure: _ => transport.Json("/search", """{"items":[{"link":"https://b.example","snippet":"two"}]}"""));
        using var http = new AdvisorHttp(transport);
        _settings.Provider = SearchProvider.Custom;
        var hits = await new GuideSearch(http, plugin).FindAsync(_settings, new("公开任务", 2, Page: 4), default);
        Assert.Equal(["one", "two"], hits.Select(x => x.Snippet));
        Assert.Empty(plugin.Queries);
        Assert.Equal(2, transport.Requests.Count);
        Assert.Contains("pageno=5", transport.Requests[1].Uri.Query);
        Assert.All(transport.Requests, req =>
        {
            Assert.Equal("custom.example", req.Uri.Host);
            Assert.DoesNotContain("Authorization", req.Headers.Keys);
        });
    }

    /// <summary>仅在工具可用时引导检索，并允许模型只观察、无需发起请求或提交建议。</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SearchPriorityFollowsToolAvailability(bool enabled, bool hasService)
    {
        _settings.SearchEnabled = enabled;
        var transport = new StubHandler().Json("/v1/chat/completions",
            """{"choices":[{"message":{"content":"{\"state\":\"waiting\"}"}}]}""");
        using var http = new AdvisorHttp(transport);
        var input = new AdvisorInput("game", "goal", [1], Search: hasService ? new GuideSearch(http, new Plugin()) : null);
        var result = await new AdvisorModel(http).AssessAsync(_settings, input, default);
        var request = JsonNode.Parse(Assert.Single(transport.Requests).Body)!;
        var prompt = request["messages"]![0]!["content"]!.GetValue<string>();
        var available = enabled && hasService;
        Assert.Equal(available, prompt.Contains("优先调用 web_search", StringComparison.Ordinal));
        var review = request["messages"]![1]!["content"]![1]!["text"]!.GetValue<string>();
        Assert.Equal(available, review.Contains("本步暂无检索记录", StringComparison.Ordinal));
        Assert.Equal(available, request["tools"]!.AsArray().Any(t => t!["function"]!["name"]!.ToString() == "web_search"));
        Assert.Equal(0, result.SearchCount);
        Assert.Empty(result.Hint);
    }

    /// <summary>记录和纠偏共用步骤原文。观察即使夹带操作字段也不提交、不暂停、不重规划。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObservationAndCorrectionUseVisibleStepText(bool correct)
    {
        var name = correct ? "send_to_lumine" : "record_observation";
        var reply = Call(name, new
        {
            taskUpdate = new { stepText = "Enter vault", task = "All missions", reason = "Log" },
            message = "Walk", expected = "Inside", replan = true, seconds = 90,
            state = "progress", goalChange = "Gate opened", evidence = "Open gate", stepMemory = "Found key",
            nextObservationSeconds = 4, reviewHoldSeconds = 5,
        });
        var handler = new StubHandler().Json("/v1/chat/completions", reply);
        _settings.AllowTimedWait = true;
        using var http = new AdvisorHttp(handler);
        var result = await new AdvisorModel(http).AssessAsync(_settings, new("game", "All missions", [1]), default);
        Assert.Equal(new TaskUpdate("Enter vault", "Log"), result.TaskUpdate);
        Assert.Equal("Found key", result.StepMemory);
        Assert.Equal("progress", result.State);
        Assert.Equal(4, result.NextObservationSeconds);
        Assert.Equal(correct ? "Walk" : "", result.Hint);
        Assert.Equal(correct, result.Replan);
        Assert.Null(result.WaitSeconds);
        Assert.Equal(correct ? 5d : (double?)null, result.ReviewHoldSeconds);
        var schemas = JsonNode.Parse(Assert.Single(handler.Requests).Body)!["tools"]!.AsArray();
        var fields = schemas.Single(t => t!["function"]!["name"]!.ToString() == name)!
            ["function"]!["parameters"]!["properties"]!.AsObject();
        Assert.Equal(correct, fields.ContainsKey("message"));
        Assert.Equal(correct, fields.ContainsKey("replan"));
        Assert.Equal(correct, fields.ContainsKey("reviewHoldSeconds"));
        Assert.NotNull(fields["taskUpdate"]!["properties"]!["stepText"]);
        Assert.Null(fields["taskUpdate"]!["properties"]!["task"]);
    }

    /// <summary>观察与显式发送共享任务字段，模型收到的用户原始目标保持不变。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GoalAndTrackedTaskAreSeparateFromStepAndMessage(bool send)
    {
        var update = new TaskUpdate("Reach pier", "Map confirms pier");
        var report = new { taskUpdate = update, objective = "Refill", message = "Follow the marker" };
        var reply = send ? Call("send_to_lumine", report) : JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = JsonSerializer.Serialize(report, JsonSerializerOptions.Web) } } },
        });
        var handler = new StubHandler().Json("/v1/chat/completions", reply);
        using var http = new AdvisorHttp(handler);
        var input = new AdvisorInput("game", "Find port", [1], TrackedTask: "Reach harbor");
        var result = await new AdvisorModel(http).AssessAsync(_settings, input, default);
        var request = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
        var data = JsonNode.Parse(request["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal("Find port", data["goal"]!.GetValue<string>());
        Assert.Equal("Reach harbor", data["trackedTask"]!.GetValue<string>());
        Assert.Equal(update, result.TaskUpdate);
        Assert.Equal("Refill", result.Objective);
        Assert.Equal(send ? report.message : "", result.Hint);
    }

    /// <summary>同轮多次检索与读网页不产生自动提示。只有模型显式调用才得到完整消息。</summary>
    [Fact]
    public async Task SearchFetchAndExplicitSubmissionShareOneTurn()
    {
        const string chat = "/v1/chat/completions";
        var plugin = new Plugin();
        var transport = new StubHandler();
        _settings.Provider = SearchProvider.FreeResearch;
        using var http = new AdvisorHttp(transport);
        var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http, plugin));
        var report = new string('x', 700) + " end";
        var turns = new Queue<string>();
        for (var i = 0; i < 7; i++) turns.Enqueue(Call("web_search", new { query = "public", count = 12 }));
        turns.Enqueue(Call("web_fetch", new { sourceId = 10, offset = 300, maxCharacters = 12000 }));
        turns.Enqueue(Call("send_to_lumine", new { message = report, replan = false, nextObservationSeconds = 0 }));
        void Route()
        {
            if (turns.TryDequeue(out var json)) transport.Json(chat, json, configure: _ => Route());
        }
        Route();

        var result = await new AdvisorModel(http).AssessAsync(_settings, input, default);
        Assert.Equal(8, result.SearchCount);
        Assert.Equal(7, plugin.Queries.Count);
        Assert.Equal(("https://guide.example/10", 300, (int?)12000), Assert.Single(plugin.Pages));
        Assert.Equal(report, result.Hint);
        Assert.False(result.Replan);
        Assert.Equal(0, result.NextObservationSeconds);
        var messages = JsonNode.Parse(transport.Requests.Last().Body)!["messages"]!.AsArray();
        Assert.Contains("end-of-result", messages[3]!["content"]!.ToString());
        Assert.Contains("source-page-text", messages.Last()!["content"]!.ToString());
    }

    /// <summary>目标进展与单次建议执行结果分别取证，普通消息仍可发出。</summary>
    [Theory]
    [InlineData("progress", null, "Still locked", "unknown", "failed")]
    [InlineData("complete", " ", "", "unknown", "unknown")]
    [InlineData("progress", "One more exit found", "Still locked", "progress", "failed")]
    public async Task ProgressAndAttemptUseSeparateEvidence(string state, string? goalChange, string evidence,
        string expectedState, string expectedOutcome)
    {
        var reply = Call("send_to_lumine", new { state, goalChange, evidence, message = "Try another door", outcome = "failed" });
        var handler = new StubHandler().Json("/v1/chat/completions", reply);
        using var http = new AdvisorHttp(handler);
        var attempt = new ProgressNote("Leave", "", "", "Open door", "Outside", "pending", "attempt");
        var result = await new AdvisorModel(http).AssessAsync(_settings, new("game", "goal", [1], LastDelivery: attempt), default);
        Assert.Equal(expectedState, result.State);
        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Equal("Try another door", result.Hint);
    }

    /// <summary>等待授权、消息提交和两个复查时间必须同时具备，普通观察不能开计时器。</summary>
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    public async Task ReviewRequiresSubmittedHintAndBothTimes(bool allow, bool append, bool send, bool delay)
    {
        _settings.AllowTimedWait = allow;
        var report = new { message = "Check the exit", nextObservationSeconds = delay ? 3 : (int?)null, reviewHoldSeconds = 5 };
        var reply = send ? Call("send_to_lumine", report) : JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = JsonSerializer.Serialize(report) } } },
        });
        var handler = new StubHandler().Json("/v1/chat/completions", reply);
        using var http = new AdvisorHttp(handler);
        var result = await new AdvisorModel(http).AssessAsync(_settings,
            new("game", "goal", [1], CanAppend: append, PreviousReviewSeconds: 7.2), default);
        Assert.Equal(allow && append && send && delay ? (double?)5 : null, result.ReviewHoldSeconds);
        var request = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
        var runtime = JsonNode.Parse(request["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(allow && append ? (double?)7.2 : null, runtime["previousReviewSeconds"]?.GetValue<double>());
        Assert.Equal(allow && append, request["tools"]!.ToString().Contains("reviewHoldSeconds", StringComparison.Ordinal));
    }

    /// <summary>只允许助手通过独立工具预约一次实际输入后的复查。普通文本不能预约。</summary>
    [Theory]
    [InlineData("record_observation", true, true)]
    [InlineData("send_to_lumine", true, true)]
    [InlineData("record_observation", false, true)]
    [InlineData("send_to_lumine", true, false)]
    [InlineData("plain", true, true)]
    public async Task InputReviewRequiresAnAuthorizedTool(string tool, bool allow, bool append)
    {
        _settings.AllowTimedWait = allow;
        var request = new { message = "Look", nextObservationSeconds = 18, reviewOnInput = new { key = "K", holdSeconds = 7 } };
        var reply = tool == "plain" ? JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = JsonSerializer.Serialize(request) } } }
        }) : Call(tool, request);
        var handler = new StubHandler().Json("/v1/chat/completions", reply);
        using var http = new AdvisorHttp(handler);
        var result = await new AdvisorModel(http).AssessAsync(_settings,
            new("game", "goal", [1], CanAppend: append, InputReview: new("k", 33)), default);
        var body = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
        Assert.Equal(allow && append, body["tools"]!.ToString().Contains("reviewOnInput", StringComparison.Ordinal));
        var data = JsonNode.Parse(body["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(33, data["inputReview"]!["actionId"]!.GetValue<int>());
        Assert.Null(result.ReviewHoldSeconds);
        Assert.Equal(allow && append && tool != "plain" ? new InputReviewRequest("k", 7) : null, result.ReviewOnInput);
    }

    /// <summary>无效或冲突的复查参数不触发发送，允许助手在同一轮纠正。</summary>
    [Theory]
    [InlineData("k", 5, -1, null)]
    [InlineData("k", -1, 3, null)]
    [InlineData("unknown-input", 5, 3, null)]
    [InlineData("k", 5, 3, 4)]
    public async Task InvalidReviewCanBeCorrected(string key, double hold, double delay, int? other)
    {
        _settings.AllowTimedWait = true;
        var handler = new StubHandler();
        var retry = Call("record_observation", new { reviewOnInput = new { key = "m", holdSeconds = 0 } });
        handler.Json("/v1/chat/completions", Call("send_to_lumine", new
        {
            message = "Look", nextObservationSeconds = delay, reviewHoldSeconds = other,
            reviewOnInput = new { key, holdSeconds = hold }
        }), configure: _ => handler.Json("/v1/chat/completions", retry));
        using var http = new AdvisorHttp(handler);
        var result = await new AdvisorModel(http).AssessAsync(_settings,
            new("game", "goal", [1], CanAppend: true), default);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(new InputReviewRequest("m", 0), result.ReviewOnInput);
        Assert.Null(result.ReviewHoldSeconds);
        Assert.Empty(result.Hint);
    }

    /// <summary>普通 JSON 和只读模式均不能发起定时等待。必须由有授权的单独工具调用提交。</summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task OnlyExplicitOptedInToolCallsCanWait(bool allow, bool append, bool submit)
    {
        _settings.AllowTimedWait = allow;
        var reply = submit ? Call("wait_in_game", new { seconds = 88.5, reason = "Observe", nextObservationSeconds = 7 }) :
            """{"choices":[{"message":{"content":"{\"state\":\"waiting\",\"waitSeconds\":88.5,\"seconds\":88.5,\"nextObservationSeconds\":7}"}}]}""";
        var handler = new StubHandler().Json("/v1/chat/completions", reply);
        using var http = new AdvisorHttp(handler);
        var input = new AdvisorInput("game", "goal", [1], CanAppend: append, WaitRemainingSeconds: 2);
        var result = await new AdvisorModel(http).AssessAsync(_settings, input, default);
        Assert.Equal(submit ? (double?)88.5 : null, result.WaitSeconds);
        Assert.Equal(7, result.NextObservationSeconds);
        Assert.Empty(result.Hint);
        var request = JsonNode.Parse(Assert.Single(handler.Requests).Body)!;
        Assert.Equal(allow && append, request["tools"]!.AsArray().Any(t =>
            t!["function"]!["name"]!.GetValue<string>() == "wait_in_game"));
        var data = JsonNode.Parse(request["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal(2, data["waitRemainingSeconds"]!.GetValue<double>());
    }

    /// <summary>模拟检索期间短暂出现的前置提示。</summary>
    private sealed class BriefNotice : IAdvisorHistory
    {
        /// <inheritdoc />
        public HistoryIndex Index { get; } = new(Guid.NewGuid().ToString("N"), new(0, null, null),
            new(1, 42, 42), new(0, null, null), new(0, null, null));

        /// <inheritdoc />
        public HistoryPage Read(HistoryRead request) =>
            new("decisions", null, [], Decisions: [new(42, 3, "先完成支线", "executed")]);
    }

    /// <summary>搜索、读页后都能看到短时提示。记录采纳编号，不落盘请求头、图像和无效查询。</summary>
    [Fact]
    public async Task RecheckAndTraceSources()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var transport = new StubHandler();
            const string chat = "/v1/chat/completions";
            _settings.Provider = SearchProvider.FreeResearch;
            using var http = new AdvisorHttp(transport);
            var history = new BriefNotice();
            var frame = 42;
            var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http, new Plugin()),
                Refresh: _ => Task.FromResult(new AdvisorView([2], ++frame, 5, history)));
            var send = Call("send_to_lumine", new
            {
                message = "查看任务日志", sourceIds = new[] { 1, 1, 99 },
                sourceEvidence = new[] { new { sourceId = 1, quote = "source-page-text" } },
                taskUpdate = new TaskUpdate("主线", "屏幕提示", "支线"),
            });
            transport.Json(chat, Call("web_search", new { query = "UID 123456789" }),
                configure: _ => transport.Json(chat, Call("web_search", new { query = "任务步骤", stepText = "end-of-result", count = 1 }),
                configure: _ => transport.Json(chat, Call("web_fetch", new { sourceId = 1 }),
                configure: _ => transport.Json(chat, send))));
            var result = await new AdvisorModel(http, new(folder.FullName)).AssessAsync(_settings, input, default);
            Assert.Equal("支线", result.TaskUpdate!.Prerequisite);
            Assert.Equal(new GuideLookup("任务步骤", "end-of-result", 1, 1, false), result.Lookup);
            Assert.True(Assert.Single(result.Citations!).QuoteFound);
            Assert.Equal(44, frame);
            var messages = JsonNode.Parse(transport.Requests.Last().Body)!["messages"]!.AsArray();
            Assert.Contains("先完成支线", messages.Last()!["content"]![0]!["text"]!.GetValue<string>());
            var log = File.ReadAllText(Assert.Single(folder.GetFiles()).FullName);
            Assert.DoesNotContain("local-only", log);
            Assert.DoesNotContain("123456789", log);
            Assert.DoesNotContain("base64", log);
            Assert.Contains("任务步骤", log);
            Assert.Contains("page_read", log);
            Assert.Contains("end-of-result", log);
            Assert.Contains("\"matchingSourceIds\":[1]", log);
            Assert.Contains("\"containsStep\":false", log);
            var last = JsonNode.Parse(log.Trim().Split('\n')[^1])!;
            Assert.Equal(result.TurnId, last["turnId"]!.GetValue<string>());
            Assert.Equal("[1]", last["data"]!["sourceIds"]!.ToJsonString());
        }
        finally { folder.Delete(true); }
    }

    /// <summary>静默观察同时记住任务和来源，已读取的正文不能证明其他来源含有相同内容。</summary>
    [Fact]
    public async Task ObservedCitationsAreCheckedAgainstTheirOwnSource()
    {
        const string chat = "/v1/chat/completions";
        var transport = new StubHandler();
        _settings.Provider = SearchProvider.FreeResearch;
        using var http = new AdvisorHttp(transport);
        var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http, new Plugin()));
        const string reply = """
            {"state":"progress","taskUpdate":{"task":"dialogue","reason":"journal"},
             "sourceIds":[2,3,1],"sourceEvidence":[{"sourceId":2,"quote":"source-page-text"},{"sourceId":1,"quote":"end-of-result"}]}
            """;
        var final = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = reply } } } });
        transport.Json(chat, Call("web_search", new { query = "public", count = 3 }),
            configure: _ => transport.Json(chat, Call("web_fetch", new { sourceId = 1 }),
            configure: _ => transport.Json(chat, final)));
        var result = await new AdvisorModel(http).AssessAsync(_settings, input, default);
        Assert.Empty(result.Hint);
        Assert.Equal("dialogue", result.TaskUpdate!.Task);
        var citations = result.Citations!;
        Assert.False(citations[0].QuoteFound);
        Assert.Null(citations[0].Quote);
        Assert.Null(citations[1].QuoteFound);
        Assert.True(citations[2].QuoteFound);
        Assert.Equal("end-of-result", citations[2].Quote);
    }

    /// <summary>普通文本、伪造的 hint 字段或无效网页编号不会导致发送或任意联网。</summary>
    [Fact]
    public async Task FinalJsonIsNeverAnImplicitSend()
    {
        var plugin = new Plugin();
        var transport = new StubHandler();
        _settings.Provider = SearchProvider.FreeResearch;
        using var http = new AdvisorHttp(transport);
        var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http, plugin));
        const string chat = "/v1/chat/completions";
        var data = """{"choices":[{"message":{"content":"{\"state\":\"blocked\",\"hint\":\"send\",\"message\":\"send\"}"}}]}""";
        transport.Json(chat, Call("web_fetch", new { sourceId = 12, url = "https://fake.example" }),
            configure: _ => transport.Json(chat, data));
        var result = await new AdvisorModel(http).AssessAsync(_settings, input, default);
        Assert.Empty(result.Hint);
        Assert.Empty(plugin.Pages);
    }
}
