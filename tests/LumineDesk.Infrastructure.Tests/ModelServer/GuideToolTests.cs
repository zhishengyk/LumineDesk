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

        /// <inheritdoc />
        public Task<GuideSource[]> SearchAsync(GuideRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Queries.Add(request);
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
        Assert.Equal(available, prompt.Contains("Prioritize web_search", StringComparison.Ordinal));
        Assert.Equal(available, request["tools"]!.AsArray().Any(t => t!["function"]!["name"]!.ToString() == "web_search"));
        Assert.Equal(0, result.SearchCount);
        Assert.Empty(result.Hint);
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
