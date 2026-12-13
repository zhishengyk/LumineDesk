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
    /// <summary>测试专用端点与假密钥。</summary>
    private readonly SupervisorSettings _options = new()
    {
        Enabled = true, BaseUrl = "https://model.example/v1", Model = "vision",
        ApiKey = "test-only", SearchEnabled = true, SearchUrl = "https://search.example/search",
    };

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
        var value = await model.AssessAsync(_options, new AdvisorInput("game", "goal", [1, 2, 3], [], [], []), default);
        Assert.Equal("room", value.Objective);
        var request = handler.Requests.Last();
        Assert.Equal("Bearer test-only", request.Headers["Authorization"]);
        Assert.Contains("data:image/jpeg;base64,AQID", Encoding.UTF8.GetString(request.Body));
    }

    /// <summary>不能将无工具调用的成功回复当成搜索证据。</summary>
    [Fact]
    public async Task NativeSearchRequiresToolAndCitations()
    {
        var handler = new StubHandler().Json("/v1/responses", """{"output":[{"type":"message"}]}""");
        using var http = new AdvisorHttp(handler);
        var search = new GuideSearch(http);
        await Assert.ThrowsAsync<NotSupportedException>(() => search.FindAsync(_options, "quest", default));
        handler.Json("/v1/responses", """
            {"output":[{"type":"web_search_call","status":"completed"},{"type":"message","content":[
              {"text":"Turn at the gate https://sample.example/guide","annotations":[
                {"type":"url_citation","url":"https://sample.example/guide","title":"Source"}]}]}]}
            """);
        var result = await search.FindAsync(_options, "quest", default);
        Assert.Equal("Source", Assert.Single(result).Title);
        Assert.Contains("web_search", Encoding.UTF8.GetString(handler.Requests.Last().Body));
    }

    /// <summary>独立搜索不带模型密钥或画面，关闭任一开关后不触网。</summary>
    [Theory]
    [InlineData(SearchProvider.Exa)]
    [InlineData(SearchProvider.SearXng)]
    public async Task ExternalSearchIsExplicitAndKeyless(SearchProvider provider)
    {
        _options.Provider = provider;
        var handler = new StubHandler()
            .Json("/mcp", """
                event: message
                data: {"result":{"content":[{"type":"text","text":"Title: Document\nURL: https://guide.example\nHighlights:\nTest source with usable details"}]}}
                """)
            .Json("/search", """
                {"results":[{"title":"Document","url":"https://guide.example","content":"Test source with usable details"},
                {"title":"unsafe","url":"file:///secret","content":"Local files must not be linked"}]}
                """);
        using var http = new AdvisorHttp(handler);
        var search = new GuideSearch(http);
        _options.SearchEnabled = false;
        Assert.Empty(await search.FindAsync(_options, "quest", default));
        _options.SearchEnabled = true;
        _options.Enabled = false;
        Assert.Empty(await search.FindAsync(_options, "quest", default));
        Assert.Empty(handler.Requests);
        _options.Enabled = true;
        Assert.Equal("Document", Assert.Single(await search.FindAsync(_options, "quest", default)).Title);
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
