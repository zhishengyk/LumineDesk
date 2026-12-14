using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Infrastructure.Advisor;

namespace LumineDesk.Infrastructure.Tests.ModelServer;

/// <summary>在本地模拟公开站点和助手模型，覆盖联查、独立失败和按编号阅读。</summary>
public sealed class CommunitySearchTests
{
    /// <summary>只替换媒体类型和固定字节，用于验证原图选项和日志，不涉及实际平台编码器。</summary>
    private sealed class ImageEncoder : IGuideImageEncoder
    {
        /// <summary>统计经过转换的图片总数。</summary>
        public int Calls { get; private set; }

        /// <inheritdoc />
        public Task<GuideImage> EncodeAsync(GuideImage image, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new GuideImage("image/jpeg", [1, 2, 3]));
        }
    }

    /// <summary>小节和文章都应默认转换，显式请求原图时取回原始媒体，并记录传输字节数。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SitesOfferOriginalOrCompressedImages(bool section)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10];
            var handler = Responses().Json("/upload/a.jpg", "", configure: r =>
            {
                r.Content = new ByteArrayContent(bytes);
                r.Content.Headers.ContentType = new("image/png");
            });
            var figures = new Dictionary<int, GuideFigure>
            {
                [1] = new("first", _ => Task.FromResult(new GuideImage("image/png", bytes))),
            };
            using var http = new AdvisorHttp(handler);
            var encoder = new ImageEncoder();
            var input = new AdvisorInput("demo", "goal", [7], Search: new GuideSearch(http), TrackedTask: "Hall",
                LastStepSearch: new("Guide", "Hall", 1, 1, false, Passages: [new("Guide", "Hall", true, figures)]));
            var tools = new AdvisorTools(_settings, input, new AdvisorTrace(folder.FullName), guideEncoder: encoder);
            if (!section)
                await tools.RespondAsync(Tool("site_search", new { stepText = "查看石门", count = 1 }), [], default);
            var args = new JsonObject { [section ? "sectionId" : "sourceId"] = 1, ["imageId"] = 1 };
            var messages = new List<object>();
            await tools.RespondAsync(Tool("site_read", args), messages, default);
            Assert.Contains("data:image/jpeg;base64,AQID", JsonSerializer.Serialize(messages));
            Assert.Equal(1, encoder.Calls);
            messages.Clear();
            args["original"] = true;
            await tools.RespondAsync(Tool("site_read", args), messages, default);
            Assert.Contains("data:image/png;base64,iVBORw0KGgo=", JsonSerializer.Serialize(messages));
            Assert.Equal(1, encoder.Calls);
            var log = File.ReadAllText(Assert.Single(folder.GetFiles()).FullName);
            Assert.Contains("\"originalBytes\":8", log);
            Assert.Contains("\"bytes\":3", log);
            Assert.Contains("\"originalRequested\":true", log);
            Assert.Contains("\"originalRequested\":false", log);
            Assert.Contains("\"encoderAvailable\":true", log);
            Assert.DoesNotContain("iVBORw0KGgo", log);
        }
        finally { folder.Delete(true); }
    }

    /// <summary>模拟已看到小节的下一轮，读图与多次刷新交错时应保留本帧的编号和计数。</summary>
    [Fact]
    public async Task UnavailableSiteKeepsTheSameStepWithoutClaimingNewHits()
    {
        var handler = new StubHandler().Throw(Wiki, new HttpRequestException());
        using var http = new AdvisorHttp(handler);
        var figures = new Dictionary<int, GuideFigure>
        {
            [1] = new("first", _ => Task.FromResult(new GuideImage("image/png", [1, 2, 3]))),
        };
        var match = new SiteMatch("Gate", "Chapter", "title", 1);
        var prior = new GuideLookup("Gate", "Hall", 1, 1, false, Match: match,
            Passages: [new("Guide", "Hall clue", true, figures)]);
        var input = new AdvisorInput("demo", "goal", [1], Search: new GuideSearch(http),
            TrackedTask: "Hall", LastStepSearch: prior);
        var tools = new AdvisorTools(_settings, input);
        var read = Tool("site_read", new { sectionId = 1, imageId = 1 });
        var refresh = Tool("site_search", new { site = "bwiki", stepText = "Hall", query = "gate" });
        await tools.RespondAsync(read, [], default);
        var messages = new List<object>();
        await tools.RespondAsync(refresh, messages, default);
        var reply = JsonNode.Parse(JsonSerializer.Serialize(messages.Last()))!["content"]!.GetValue<string>();
        var result = JsonNode.Parse(reply)!;
        Assert.Equal("unavailable", result["wikiStatus"]!.GetValue<string>());
        Assert.Empty(result["results"]!.AsArray());
        Assert.Equal(1, result["retainedSections"]!.GetValue<int>());
        await tools.RespondAsync(read, [], default);
        await tools.RespondAsync(refresh, [], default);
        var receipt = tools.Finish(new()).Lookup!;
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(0, receipt.Returned);
        Assert.Equal(0, receipt.TitleOrSnippetMatches);
        Assert.Same(match, receipt.Match);
        Assert.Equal(2, Assert.Single(receipt.Passages!).ImageReads![1]);
        Assert.Null(prior.Passages![0].ImageReads);
        var next = new AdvisorTools(_settings, input with { LastStepSearch = receipt });
        Assert.Contains("刷新失败", next.FrameReview);
        Assert.Contains("Hall clue", next.FrameReview);
        Assert.DoesNotContain("Hall clue", JsonSerializer.Serialize(receipt, AdvisorTools.Json));
        handler.Json(Wiki, """{"query":{"search":[]}}""");
        await next.RespondAsync(refresh, [], default);
        Assert.Null(next.Finish(new()).Lookup!.Passages);
    }

    /// <summary>不同任务、不同关键词、不再追踪及主动放弃资料都不能借故障恢复旧小节。</summary>
    [Theory]
    [InlineData("Other", "Hall", "Hall", true)]
    [InlineData("Gate", "Next", "Next", true)]
    [InlineData("Gate", "Hall", "Next", true)]
    [InlineData("Gate", "Hall", "", true)]
    [InlineData("Gate", "Hall", "Hall", false)]
    public async Task FailedRefreshDoesNotReviveUnrelatedPassages(string query, string stepText, string tracked, bool keepForStep)
    {
        using var http = new AdvisorHttp(new StubHandler().Throw(Forum, new HttpRequestException()));
        var prior = new GuideLookup("Gate", "Hall", 1, 1, false, Passages: [new("Guide", "Old", true)]);
        var input = new AdvisorInput("demo", "goal", [1], Search: new GuideSearch(http),
            TrackedTask: tracked, LastStepSearch: prior);
        var tools = new AdvisorTools(_settings, input);
        await tools.RespondAsync(Tool("site_search", new { site = "miyoushe", query, stepText, keepForStep }), [], default);
        Assert.Null(tools.Finish(new()).Lookup!.Passages);
        await tools.RespondAsync(Tool("site_search", new { site = "miyoushe", query = "Gate", stepText = "Hall" }), [], default);
        Assert.Null(tools.Finish(new()).Lookup!.Passages);
    }

    /// <summary>本轮先查到新资料又刷新失败，仍须等下一帧列出新编号才能按小节读取。</summary>
    [Fact]
    public async Task NewSectionsKeptAfterFailureDoNotReuseAnOldSectionNumber()
    {
        var handler = Responses();
        using var http = new AdvisorHttp(handler);
        var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http), TrackedTask: "查看石门",
            LastStepSearch: new("", "查看石门", 1, 1, false, Passages: [new("Old", "Old clue", true)]));
        var tools = new AdvisorTools(_settings, input);
        await tools.RespondAsync(Tool("site_search", new { stepText = "查看石门" }), [], default);
        handler.Throw(Wiki, new HttpRequestException());
        await tools.RespondAsync(Tool("site_search", new { site = "bwiki", stepText = "查看石门" }), [], default);
        var messages = new List<object>();
        await tools.RespondAsync(Tool("site_read", new { sectionId = 1 }), messages, default);
        Assert.Contains("Use a listed sectionId", JsonSerializer.Serialize(messages));
        var receipt = tools.Finish(new()).Lookup!;
        Assert.Contains("先看指示灯", Assert.Single(receipt.Passages!).Text);
    }

    /// <summary>没有本地资料路径，也没有外部插件配置。</summary>
    private readonly SupervisorSettings _settings = new()
    {
        Enabled = true, SearchEnabled = true, Provider = SearchProvider.Community, WikiProject = "demo",
        ForumGameId = "7", BaseUrl = "https://model.example/v1", ApiKey = "test-only", Model = "fake",
    };

    /// <summary>匿名全文检索的固定路径。</summary>
    private const string Wiki = "/demo/api.php";

    /// <summary>社区公开查询路径。</summary>
    private const string Forum = "/post/wapi/searchPosts";

    /// <summary>模拟接到一步工具请求的助手。</summary>
    private static JsonArray Tool(string name, object args) => new(new JsonObject
    {
        ["id"] = "example", ["function"] = new JsonObject
        {
            ["name"] = name, ["arguments"] = JsonSerializer.Serialize(args),
        },
    });

    /// <summary>目录、章节、系列名称分别出现，命中的步骤在折叠内容内。</summary>
    private static StubHandler Responses()
    {
        var handler = new StubHandler();
        var wikiText = """
            <div>目录中的系列任务</div><h3><span id="系列任务">系列任务</span></h3>
            <li><a title="大章">大章</a></li><li><a title="短篇">短篇</a></li>
            <h3>后续</h3><a title="下篇">下篇</a><p>查看石门</p>
            """;
        handler.Json(Wiki, """{"query":{"search":[{"title":"小路","snippet":"<b>查看</b>石门"}]}}""",
            configure: _ => handler.Json(Wiki, JsonSerializer.Serialize(new { parse = new { text = wikiText } })));
        var content = JsonSerializer.Serialize(new object[]
        {
            new { insert = "2、查看石门\n先看指示灯\n" },
            new { insert = new { image = "456" } },
            new { insert = new { image = "https://unknown.example/asset.jpg" } },
            new { insert = "3、继续前进\n" },
        });
        var ops = JsonSerializer.Serialize(new[] { new { insert = new { fold = new { content }, backup_text = "备用" } } });
        var body = new { retcode = 0, data = new { posts = new object[]
        {
            new { post = new { post_id = "bad", subject = "无效" } },
            new { post = new { post_id = "123", subject = "路线", content = "简介", structured_content = ops },
                image_list = new[] { new { image_id = 456, url = "https://upload-bbs.miyoushe.com/upload/a.jpg" } } },
        } } };
        return handler.Json(Forum, JsonSerializer.Serialize(body));
    }

    /// <summary>模拟上游首张图片阻塞。后续图片应照常发送，只有成功取得的图会记入已读。</summary>
    [Fact]
    public async Task SlowSiteImageDoesNotBlockTheRestOfTheBatch()
    {
        var reads = 0;
        var figures = new Dictionary<int, GuideFigure>
        {
            [1] = new("first", async token =>
            {
                reads++;
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException();
            }),
            [2] = new("second", _ => Task.FromResult(new GuideImage("image/png", [1, 2, 3]))),
        };
        var section = new SitePassage("Guide", "Hall", true, figures);
        using var http = new AdvisorHttp(new StubHandler());
        var input = new AdvisorInput("demo", "goal", [1], Search: new GuideSearch(http), TrackedTask: "Hall",
            LastStepSearch: new("Guide", "Hall", 1, 1, false, Passages: [section]));
        var tools = new AdvisorTools(_settings, input);
        var messages = new List<object>();
        var calls = Tool("site_read", new { sectionId = 1, imageId = 1, timeoutSeconds = 0.03 });
        var second = Tool("site_read", new { sectionId = 1, imageId = 2, timeoutSeconds = 0 });
        second[0]!["id"] = "second";
        calls.Add(second[0]!.DeepClone());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await tools.RespondAsync(calls, messages, stop.Token);
        var text = JsonSerializer.Serialize(messages);
        Assert.Contains("timed out", text);
        Assert.Contains("data:image/png;base64,AQID", text);
        Assert.Equal(1, reads);
        var counts = tools.Finish(new()).Lookup!.Passages![0].ImageReads!;
        Assert.Equal(1, Assert.Single(counts).Value);
        Assert.False(counts.ContainsKey(1));
        Assert.True(counts.ContainsKey(2));
    }

    /// <summary>上层取消先于工具时限时，必须立刻终止整批，不能将用户停止误报为网络超时。</summary>
    [Fact]
    public async Task StoppingDuringSiteReadStillCancelsTheTurn()
    {
        using var stop = new CancellationTokenSource();
        var figures = new Dictionary<int, GuideFigure>
        {
            [1] = new("first", token =>
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException();
            }),
        };
        using var http = new AdvisorHttp(new StubHandler());
        var input = new AdvisorInput("demo", "goal", [1], Search: new GuideSearch(http), TrackedTask: "Hall",
            LastStepSearch: new("Guide", "Hall", 1, 1, false, Passages: [new("Guide", "Hall", true, figures)]));
        var tools = new AdvisorTools(_settings, input);
        var messages = new List<object>();
        var call = Tool("site_read", new { sectionId = 1, imageId = 1 });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.RespondAsync(call, messages, stop.Token));
        Assert.DoesNotContain("timed out", JsonSerializer.Serialize(messages));
    }

    /// <summary>首条推荐来自折叠段，原文按需读图，日志及下一次观察均不保存正文或读页凭据。</summary>
    [Fact]
    public async Task LiveSourcesAndFiguresAreOnlyAvailableDuringThisTurn()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var handler = Responses();
            using var http = new AdvisorHttp(handler);
            var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http));
            var tools = new AdvisorTools(_settings, input, new AdvisorTrace(folder.FullName));
            var schema = JsonSerializer.Serialize(tools.Schemas());
            Assert.Contains("site_search", schema);
            Assert.Contains("site_read", schema);
            Assert.DoesNotContain("guide_search", schema);
            Assert.DoesNotContain("web_search", schema);
            Assert.DoesNotContain("savedOnly", schema);
            var messages = new List<object>();
            await tools.RespondAsync(Tool("site_search", new { stepText = "查看石门", count = 1 }), messages, default);
            var reply = JsonNode.Parse(JsonSerializer.Serialize(messages.Last()))!["content"]!.GetValue<string>();
            var result = JsonNode.Parse(reply)!;
            Assert.Equal("短篇", result["series"]!.GetValue<string>());
            var article = Assert.Single(result["results"]!.AsArray());
            Assert.Equal("Miyoushe", article!["via"]!.GetValue<string>());
            Assert.Contains("先看指示灯", article["snippet"]!.GetValue<string>());
            Assert.Equal(4, handler.Requests.Count);
            Assert.Contains("keyword=小路", Uri.UnescapeDataString(handler.Requests[2].Uri.Query));
            Assert.Contains("keyword=短篇", Uri.UnescapeDataString(handler.Requests.Last().Uri.Query));
            Assert.All(handler.Requests, request => Assert.False(request.Headers.ContainsKey("Authorization")));
            messages.Clear();
            var read = Tool("site_read", new { sourceId = 1, find = "先看" });
            await tools.RespondAsync(read, messages, default);
            var page = JsonNode.Parse(JsonNode.Parse(JsonSerializer.Serialize(messages.Last()))!["content"]!.GetValue<string>())!;
            Assert.Single(page["figures"]!.AsArray());
            Assert.Contains("继续前进", page["text"]!.GetValue<string>());
            Assert.DoesNotContain("备用", page["text"]!.GetValue<string>());
            Assert.Equal(4, handler.Requests.Count);
            var finish = tools.Finish(new JsonObject
            {
                ["sourceIds"] = new JsonArray(1),
                ["sourceEvidence"] = new JsonArray(new JsonObject { ["sourceId"] = 1, ["quote"] = "先看指示灯" }),
            });
            Assert.True(Assert.Single(finish.Citations!).QuoteFound);
            Assert.Null(finish.Citations![0].Quote);
            Assert.Null(finish.GuideReference);
            var log = File.ReadAllText(Assert.Single(folder.GetFiles()).FullName);
            Assert.DoesNotContain("先看指示灯", log);
            Assert.DoesNotContain("search_results", log);
            messages.Clear();
            await new AdvisorTools(_settings, input).RespondAsync(read, messages, default);
            Assert.Contains("from this turn", JsonSerializer.Serialize(messages.Last()));
        }
        finally { folder.Delete(true); }
    }

    /// <summary>专题命中依据本轮可见标题与摘要。部分匹配时保留原结果，是否再搜仍由模型选择。</summary>
    [Theory]
    [InlineData("路线 查看石门", 1)]
    [InlineData("路线　查看石门", 1)]
    [InlineData("长路 查看石门", 0)]
    [InlineData("长路", 0)]
    public async Task TopicCoverageCountsTermsWithoutRetryingOrHidingArticles(string phrase, int expected)
    {
        var handler = Responses();
        using var http = new AdvisorHttp(handler);
        var tools = new AdvisorTools(_settings, new("game", "goal", [1], Search: new GuideSearch(http)));
        var messages = new List<object>();
        await tools.RespondAsync(Tool("site_search", new { topic = phrase }), messages, default);
        var reply = JsonNode.Parse(JsonSerializer.Serialize(messages.Last()))!["content"]!.GetValue<string>();
        var result = JsonNode.Parse(reply)!;
        var hit = Assert.Single(result["results"]!.AsArray());
        if (expected > 0) Assert.Contains("查看石门", hit!["snippet"]!.GetValue<string>());
        Assert.Equal(expected, result["topicMatches"]!.GetValue<int>());
        Assert.Equal(expected == 0, result["review"] is not null);
        Assert.Contains("keyword=" + phrase, Uri.UnescapeDataString(Assert.Single(handler.Requests).Uri.Query));
        Assert.Null(tools.Finish(new()).Lookup);
    }

    /// <summary>原文检索不能把分散在文章标题和正文里的词识别为任务步骤。</summary>
    [Fact]
    public async Task StepSearchDoesNotAssembleAnObjectiveFromSeparateTerms()
    {
        var handler = Responses();
        using var http = new AdvisorHttp(handler);
        var response = await new GuideSearch(http).QuerySitesAsync(_settings, new(null, "路线 查看石门", "miyoushe"), default);
        var hit = Assert.Single(response.Articles);
        Assert.False(hit.HasSection);
        Assert.Null(hit.RelatedLine);
        Assert.Equal("简介", hit.Source.Snippet);
    }

    /// <summary>额外查地图只发送公开关键词，可看到图片数量，原步骤与它的资料不被覆盖。</summary>
    [Fact]
    public async Task TopicLookupDoesNotReplaceTheActiveStep()
    {
        var handler = Responses();
        using var http = new AdvisorHttp(handler);
        var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http), TrackedTask: "查看石门");
        var tools = new AdvisorTools(_settings, input);
        await tools.RespondAsync(Tool("site_search", new { stepText = "查看石门" }), [], default);
        var messages = new List<object>();
        await tools.RespondAsync(Tool("site_search", new { topic = " 小镇地图 ", stepText = "查看石门", query = "无关" }),
            messages, default);
        var reply = JsonNode.Parse(JsonSerializer.Serialize(messages.Last()))!["content"]!.GetValue<string>();
        var item = Assert.Single(JsonNode.Parse(reply)!["results"]!.AsArray());
        Assert.Equal(1, item!["figureCount"]!.GetValue<int>());
        var request = handler.Requests.Last();
        Assert.Equal("bbs-api.miyoushe.com", request.Uri.Host);
        Assert.Contains("keyword=小镇地图", Uri.UnescapeDataString(request.Uri.Query));
        Assert.DoesNotContain("查看石门", Uri.UnescapeDataString(request.Uri.Query));
        Assert.False(request.Headers.ContainsKey("Authorization"));
        await tools.RespondAsync(Tool("site_search", new { topic = "https://unknown.example/" }), [], default);
        Assert.Equal(5, handler.Requests.Count);
        var lookup = tools.Finish(new()).Lookup!;
        Assert.Equal("查看石门", lookup.StepText);
        Assert.Contains("先看指示灯", Assert.Single(lookup.Passages!).Text);
    }

    /// <summary>上局的依据仅在无追踪、未检索且已开启直查时提示，不自动发网络请求。</summary>
    [Fact]
    public void PriorStepIsUnverifiedAndOnlyAvailableBeforeLookup()
    {
        var handler = Responses();
        using var http = new AdvisorHttp(handler);
        var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http),
            UnverifiedStep: new("Open door", "Chapter two", 42));
        var text = new AdvisorTools(_settings, input).FrameReview;
        Assert.Contains("待核实", text);
        Assert.Contains("Open door", text);
        Assert.Contains("Chapter two", text);
        Assert.DoesNotContain("Open door", new AdvisorTools(_settings, input with { TrackedTask = "Next" }).FrameReview);
        var seen = input with { LastStepSearch = new("Map", "Unknown", 0, 0, false) };
        Assert.DoesNotContain("Open door", new AdvisorTools(_settings, seen).FrameReview);
        _settings.SearchEnabled = false;
        Assert.DoesNotContain("Open door", new AdvisorTools(_settings, input).FrameReview);
        Assert.Empty(handler.Requests);
    }

    /// <summary>命中小节只用于当前步骤。模型可关闭沿用，换步、关闭搜索与普通序列化均不携带原文。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MatchedSectionIsOnlyVisibleOnTheSameStep(bool keep)
    {
        var handler = Responses();
        using var http = new AdvisorHttp(handler);
        var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http), TrackedTask: "查看石门");
        var tools = new AdvisorTools(_settings, input);
        Assert.Contains("本步还没查", tools.FrameReview);
        await tools.RespondAsync(Tool("site_search", new { stepText = "查看石门", keepForStep = keep }), [], default);
        var lookup = tools.Finish(new()).Lookup!;
        Assert.Equal(keep, lookup.Passages is { Length: 1 });
        Assert.DoesNotContain("先看指示灯", JsonSerializer.Serialize(lookup, AdvisorTools.Json));
        var next = input with { LastStepSearch = lookup };
        Assert.Equal(keep, new AdvisorTools(_settings, next).FrameReview.Contains("先看指示灯"));
        Assert.DoesNotContain("先看指示灯", new AdvisorTools(_settings, next with { TrackedTask = "离开" }).FrameReview);
        _settings.SearchEnabled = false;
        Assert.DoesNotContain("先看指示灯", new AdvisorTools(_settings, next).FrameReview);
        Assert.Equal(4, handler.Requests.Count);
    }

    /// <summary>只采纳该段实际插入的图片。正文写出的伪图号和下一步的配图不在授权范围内。</summary>
    [Fact]
    public async Task LiveSectionFiguresUseRichTextPositionsAndExpireOnStepChange()
    {
        var reads = 0;
        var inserts = JsonSerializer.Serialize(new object[]
        {
            new { insert = "\n1、前言\n" }, new { insert = new { image = "first" } },
            new { insert = "2.6、打开门\n看指示牌 [图 1]\r\n\n" }, new { insert = new { image = "second" } },
            new { insert = "·3.回去\n" }, new { insert = new { image = "third" } },
        });
        var hit = JsonSerializer.SerializeToElement(new { post = new
            { post_id = "12", subject = "地图", structured_content = inserts } });
        var article = ForumArticle.Parse(hit, "打开门", (image, caption) => new GuideFigure(caption, _ =>
        {
            Assert.Equal("second", image);
            reads++;
            return Task.FromResult(new GuideImage("image/png", [1, 2, 3]));
        }))!;
        Assert.Contains("[图 2]", article.Source.Snippet);
        Assert.DoesNotContain("回去", article.Source.Snippet);
        Assert.Equal(2, Assert.Single(article.SectionFigures!).Key);
        var passage = new SitePassage("地图", article.Source.Snippet, true, article.SectionFigures);
        using var http = new AdvisorHttp(new StubHandler());
        var input = new AdvisorInput("demo", "goal", [1], Search: new GuideSearch(http), TrackedTask: "打开门",
            LastStepSearch: new("地图", "打开门", 1, 1, false, Passages: [passage]));
        var tools = new AdvisorTools(_settings, input);
        Assert.Contains("\"imageIds\":[2]", tools.FrameReview);
        Assert.Equal(0, reads);
        var messages = new List<object>();
        var read = Tool("site_read", new { sectionId = 1, imageId = 2 });
        await tools.RespondAsync(read, messages, default);
        Assert.Contains("data:image/png;base64,AQID", JsonSerializer.Serialize(messages));
        await tools.RespondAsync(read, [], default);
        var lookup = tools.Finish(new()).Lookup!;
        Assert.Equal(2, Assert.Single(lookup.Passages!).ImageReads![2]);
        Assert.Null(passage.ImageReads);
        Assert.Contains("\"imageReads\":{\"2\":2}", new AdvisorTools(_settings, input with { LastStepSearch = lookup }).FrameReview);
        Assert.Null(tools.Finish(new()).GuideReference);
        await tools.RespondAsync(Tool("site_read", new { sectionId = 1, imageId = 1 }), [], default);
        await tools.RespondAsync(Tool("site_read", new { sectionId = 1, imageId = 3 }), [], default);
        await new AdvisorTools(_settings, input with { TrackedTask = "回去" }).RespondAsync(read, [], default);
        Assert.Equal(2, reads);
    }

    /// <summary>图前文字可能跨样式，连图共享同一行，读图才附上对应的原文。</summary>
    [Fact]
    public async Task IllustrationLabelUsesTheFullRichTextLine()
    {
        var blocks = JsonSerializer.Serialize(new object[]
        {
            new { insert = "1、调整时针\n将指针" }, new { insert = "移到", attributes = new { bold = true } },
            new { insert = "正午" }, new { insert = "。\r\n" }, new { insert = new { image = "a" } },
            new { insert = "\n" }, new { insert = new { image = "b" } },
            new { insert = "2、离开\n" }, new { insert = new { image = "c" } },
        });
        var hit = JsonSerializer.SerializeToElement(new { post = new
            { post_id = "70", subject = "探索", structured_content = blocks } });
        var article = ForumArticle.Parse(hit, "调整时针", (_, caption) =>
            new GuideFigure(caption, _ => Task.FromResult(new GuideImage("image/png", [1]))))!;
        var page = await article.Read(default);
        Assert.Equal(["将指针移到正午。", "将指针移到正午。", "2、离开"], page.Figures.Select(f => f.Caption));
        var section = new SitePassage("探索", article.Source.Snippet, true, article.SectionFigures);
        using var http = new AdvisorHttp(new StubHandler());
        var tools = new AdvisorTools(_settings, new("demo", "goal", [1], Search: new GuideSearch(http),
            TrackedTask: "调整时针", LastStepSearch: new("探索", "调整时针", 1, 1, false, Passages: [section])));
        var messages = new List<object>();
        await tools.RespondAsync(Tool("site_read", new { sectionId = 1, imageId = 2 }), messages, default);
        var label = JsonSerializer.SerializeToNode(messages.Last())!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("将指针移到正午。", label);
        Assert.DoesNotContain("离开", label);
        Assert.Contains("imageId 2", label);
    }

    /// <summary>首个图组后可能是后续任务。允许模型展开后文，但不自动把后面的图当成本步提示。</summary>
    [Fact]
    public async Task IllustrationsStayWithTheirParagraphAndFollowingTextIsAvailableOnRequest()
    {
        var reads = 0;
        var rich = JsonSerializer.Serialize(new object[]
        {
            new { insert = "导语\n回到广场\n参考下图\n" },
            new { insert = new { image = "east" } }, new { insert = "\r\n" },
            new { insert = new { image = "west" } }, new { insert = "进入遗迹\n" },
            new { insert = new { image = "ruin" } }, new { insert = "·10调查墙壁\n" },
            new { insert = new { image = "wall" } },
        });
        var hit = JsonSerializer.SerializeToElement(new { post = new
            { post_id = "62", subject = "找路", structured_content = rich } });
        var article = ForumArticle.Parse(hit, "回到广场", (image, caption) => new GuideFigure(caption, _ =>
        {
            Assert.Equal("ruin", image);
            reads++;
            return Task.FromResult(new GuideImage("image/png", [1, 2, 3]));
        }))!;
        Assert.Equal([1, 2], article.SectionFigures!.Keys);
        Assert.Contains("[图 2]", article.Source.Snippet);
        Assert.DoesNotContain("进入遗迹", article.Source.Snippet);
        Assert.Equal(3, Assert.Single(article.Following!.Figures!).Key);
        Assert.DoesNotContain("调查墙壁", article.Following.Text);
        Assert.Contains("调查墙壁", (await article.Read(default)).Body);
        Assert.Equal(4, article.FigureCount);
        var section = new SitePassage("找路", article.Source.Snippet, true, article.SectionFigures, Following: article.Following);
        using var http = new AdvisorHttp(new StubHandler());
        var input = new AdvisorInput("demo", "goal", [1], Search: new GuideSearch(http), TrackedTask: "回到广场",
            LastStepSearch: new("找路", "回到广场", 1, 1, false, Passages: [section]));
        var tools = new AdvisorTools(_settings, input);
        Assert.DoesNotContain("进入遗迹", tools.FrameReview);
        Assert.Contains("\"hasFollowing\":true", tools.FrameReview);
        var messages = new List<object>();
        await tools.RespondAsync(Tool("site_read", new { sectionId = 1 }), messages, default);
        var reply = JsonNode.Parse(JsonSerializer.Serialize(messages.Last()))!["content"]!.GetValue<string>();
        Assert.Contains("进入遗迹", JsonNode.Parse(reply)!["followingText"]!.GetValue<string>());
        Assert.Equal(3, Assert.Single(JsonNode.Parse(reply)!["followingImageIds"]!.AsArray())!.GetValue<int>());
        Assert.Equal(0, reads);
        await tools.RespondAsync(Tool("site_read", new { sectionId = 1, imageId = 3 }), [], default);
        await tools.RespondAsync(Tool("site_read", new { sectionId = 1, imageId = 4 }), [], default);
        Assert.Equal(1, reads);
        Assert.Equal(1, Assert.Single(tools.Finish(new()).Lookup!.Passages!).ImageReads![3]);
    }

    /// <summary>同名标题分散在不同阶段时，提供编号目录。图注和图片编号来自富文本，按需读图且随步骤失效。</summary>
    [Fact]
    public async Task RepeatedHeadingsExposeAnIllustratedIndexWithoutFetchingImages()
    {
        var reads = new List<string>();
        var inserts = JsonSerializer.Serialize(new object[]
        {
            new { insert = "30分钟\n0.前言\n" }, new { insert = new { image = "cover" } },
            new { insert = "\r\n1.检查仪表\n查看左表\n" }, new { insert = new { image = "dial" } },
            new { insert = "2.进入车间\n[图 99]\n3.检查仪表\n查看右表\n" }, new { insert = new { image = "control" } },
            new { insert = "4.退出车间\n5.检查仪表\n打开柜门\n" }, new { insert = new { image = "panel" } },
            new { insert = "6.更换零件\n拉动把手\n" }, new { insert = new { image = "handle" } },
        });
        var hit = JsonSerializer.SerializeToElement(new { post = new
            { post_id = "16", subject = "维修", structured_content = inserts } });
        var a = ForumArticle.Parse(hit, "检查仪表", (image, caption) => new GuideFigure(caption, _ =>
        {
            reads.Add(image);
            return Task.FromResult(new GuideImage("image/png", [1]));
        }))!;
        Assert.Equal([2, 3, 4, 5], a.SectionFigures!.Keys);
        Assert.DoesNotContain("前言", a.Source.Snippet);
        Assert.Contains("3.检查仪表", a.Source.Snippet);
        Assert.Contains("[图 3]查看右表", a.Source.Snippet);
        Assert.Contains("[图 5]拉动把手", a.Source.Snippet);
        Assert.DoesNotContain("[图 99]", a.Source.Snippet);
        Assert.Contains("[图 99]", (await a.Read(default)).Body);
        var entry = new SitePassage("维修", a.Source.Snippet, true, a.SectionFigures);
        using var http = new AdvisorHttp(new StubHandler());
        var input = new AdvisorInput("demo", "goal", [1], Search: new GuideSearch(http), TrackedTask: "检查仪表",
            LastStepSearch: new("维修", "检查仪表", 1, 1, false, Passages: [entry]));
        var tools = new AdvisorTools(_settings, input);
        Assert.Contains("6.更换零件", tools.FrameReview);
        Assert.Empty(reads);
        var read = Tool("site_read", new { sectionId = 1, imageId = 5 });
        await tools.RespondAsync(read, [], default);
        await tools.RespondAsync(Tool("site_read", new { sectionId = 1, imageId = 99 }), [], default);
        await new AdvisorTools(_settings, input with { TrackedTask = "关机" }).RespondAsync(read, [], default);
        Assert.Equal(["handle"], reads);
    }

    /// <summary>正文重复、标题只是前缀相同或含有计数时，都不误切换到整篇目录。</summary>
    [Theory]
    [InlineData("再次检查仪表")]
    [InlineData("检查仪表（1/2）")]
    [InlineData("检查仪表和控制盘")]
    public void OnlyIdenticalHeadingsSelectTheIndex(string next)
    {
        var inserts = JsonSerializer.Serialize(new object[]
        {
            new { insert = "1.检查仪表\n检查仪表并记下读数\n" }, new { insert = new { image = "dial" } },
            new { insert = $"2.{next}\n另一处\n" }, new { insert = new { image = "panel" } },
        });
        var hit = JsonSerializer.SerializeToElement(new { post = new
            { post_id = "17", subject = "维修", structured_content = inserts } });
        var a = ForumArticle.Parse(hit, "检查仪表", (_, caption) =>
            new GuideFigure(caption, _ => throw new InvalidOperationException()))!;
        Assert.DoesNotContain("另一处", a.Source.Snippet);
        Assert.Equal(1, Assert.Single(a.SectionFigures!).Key);
    }

    /// <summary>段落内的单级子列表不会截断多级标题。未闭合、编号中断或跨章节时只留预览图。</summary>
    [Theory]
    [InlineData("2.7、", "2、", "2.8、", true)]
    [InlineData("8.9、", "2、", "8.10、", true)]
    [InlineData("2.7、", "2、", "2.9、", false)]
    [InlineData("2.7、", "2、", "3.8、", false)]
    [InlineData("2.7、", "4、", "2.8、", false)]
    [InlineData("2.7、", "2、", "", false)]
    [InlineData("7、", "2、", "8、", false)]
    public void SubstepsStayInsideTheirNumberedParent(string start, string second, string next, bool expand)
    {
        var blocks = JsonSerializer.Serialize(new object[]
        {
            new { insert = $"{start}修复钟楼\n总览\n" }, new { insert = new { image = "map" } },
            new { insert = "\r\n操作流程\n1、查找指针\n" }, new { insert = new { image = "clock" } },
            new { insert = $"\n{second}检查时间\n" }, new { insert = new { image = "hour" } },
            new { insert = $"\n\r\n{next}离开街区\n" }, new { insert = new { image = "exit" } },
        });
        var post = JsonSerializer.SerializeToElement(new { post = new
            { post_id = "66", subject = "城市", structured_content = blocks } });
        var section = ForumArticle.Parse(post, "修复钟楼", (_, caption) =>
            new GuideFigure(caption, _ => throw new InvalidOperationException()))!;
        Assert.Equal(expand, section.Source.Snippet.Contains("检查时间"));
        Assert.DoesNotContain("离开街区", section.Source.Snippet);
        Assert.Equal(expand ? new[] { 1, 2, 3 } : [1], section.SectionFigures!.Keys);
        Assert.Null(section.Following);
    }

    /// <summary>同一步的连续计数保留各段配图和文字，到下一步、另一组计数或跳号时停止。</summary>
    [Theory]
    [InlineData("4.返回广场")]
    [InlineData("4.调查沿途的钟（1/4）")]
    [InlineData("4.调查沿途的钟（4/4）")]
    [InlineData("4.调查沿途的钟（5/5）")]
    [InlineData("4.调查沿途的钟并返回（4/4）")]
    public void RetainCountedPartsOfTheSameStep(string next)
    {
        var rich = JsonSerializer.Serialize(new object[]
        {
            new { insert = "序章\n" }, new { insert = new { image = "intro" } },
            new { insert = "1.调查沿途的钟（2/4）\n西门\n" }, new { insert = new { image = "gate" } },
            new { insert = "\n2.调查沿途的钟 (3/4)\n书房\n" }, new { insert = new { image = "desk" } },
            new { insert = "\n3.调查沿途的钟（4／4）\n南楼\n" }, new { insert = new { image = "tower" } },
            new { insert = $"\n{next}\n无关内容\n" }, new { insert = new { image = "other" } },
        });
        var hit = JsonSerializer.SerializeToElement(new { post = new
            { post_id = "88", subject = "钟楼", structured_content = rich } });
        var article = ForumArticle.Parse(hit, "调查沿途的钟", (_, caption) =>
            new GuideFigure(caption, _ => throw new InvalidOperationException()))!;
        Assert.Contains("西门", article.Source.Snippet);
        Assert.Contains("书房", article.Source.Snippet);
        Assert.Contains("南楼", article.Source.Snippet);
        Assert.Contains("（4／4）", article.Source.Snippet);
        Assert.DoesNotContain("无关内容", article.Source.Snippet);
        Assert.Equal([2, 3, 4], article.SectionFigures!.Keys);
    }

    /// <summary>进度不可信或未形成连续同级标题时，不能把下一步的配图并入本步。</summary>
    [Theory]
    [InlineData("3.查看装置（2/3）")]
    [InlineData("2.查看装置（2/4）")]
    [InlineData("2.查看装置（4/3）")]
    [InlineData("2.查看装置（2）")]
    [InlineData("2.查看装置")]
    [InlineData("2.查看装置的状态（2/3）")]
    public void SkipUnrelatedOrInvalidCounter(string next)
    {
        var rich = JsonSerializer.Serialize(new object[]
        {
            new { insert = "导语\n1.查看装置（1/3）\n" }, new { insert = new { image = "first" } },
            new { insert = $"\n{next}\n另一处\n" }, new { insert = new { image = "other" } },
        });
        var hit = JsonSerializer.SerializeToElement(new { post = new
            { post_id = "91", subject = "装置", structured_content = rich } });
        var article = ForumArticle.Parse(hit, "查看装置", (_, caption) =>
            new GuideFigure(caption, _ => throw new InvalidOperationException()))!;
        Assert.DoesNotContain("另一处", article.Source.Snippet);
        Assert.Equal(1, Assert.Single(article.SectionFigures!).Key);
    }

    /// <summary>连续的同级标题之间保留所有图组。跳号、章节变化和普通正文不能证明整个后文仍属本步。</summary>
    [Theory]
    [InlineData("7.", "8.", true)]
    [InlineData("·11.", "·12.", true)]
    [InlineData("·9.", "·10", true)]
    [InlineData("2.9、", "2.10、", true)]
    [InlineData("2.9、", "3.10、", false)]
    [InlineData("7.", "9.", false)]
    [InlineData("", "8.", false)]
    public void ConsecutiveSectionsKeepAllTheirOwnIllustrations(string start, string end, bool complete)
    {
        var rich = JsonSerializer.Serialize(new object[]
        {
            new { insert = $"导语\n{start}前往钟楼\n从大门进\n" }, new { insert = new { image = "door" } },
            new { insert = "①上楼\n" }, new { insert = new { image = "stairs" } },
            new { insert = "②敲钟\n" }, new { insert = new { image = "bell" } },
            new { insert = $"\n{end}回到广场\n" }, new { insert = new { image = "exit" } },
        });
        var hit = JsonSerializer.SerializeToElement(new { post = new
            { post_id = "62", subject = "找路", structured_content = rich } });
        var article = ForumArticle.Parse(hit, "前往钟楼", (_, caption) =>
            new GuideFigure(caption, _ => throw new InvalidOperationException()))!;
        Assert.Equal(complete, article.Source.Snippet.Contains("②敲钟"));
        Assert.Equal(complete ? 3 : 1, article.SectionFigures!.Count);
        Assert.DoesNotContain("回到广场", article.Source.Snippet);
        if (complete) Assert.Null(article.Following);
        else Assert.Equal([2, 3], article.Following!.Figures!.Keys);
    }

    /// <summary>不同章节有同名步骤时采用模型给出的任务名，避免默认选错第一个词条。</summary>
    [Fact]
    public async Task QuestNameDisambiguatesSharedSteps()
    {
        var handler = Responses();
        handler.Json(Wiki, """{"query":{"search":[{"title":"旧城"},{"title":"小路"}]}}""",
            configure: _ => handler.Json(Wiki, """{"parse":{"text":"<p>查看石门</p>"}}"""));
        using var http = new AdvisorHttp(handler);
        var result = await new GuideSearch(http).QuerySitesAsync(_settings, new("小路", "查看石门"), default);
        Assert.Contains("page=小路", Uri.UnescapeDataString(handler.Requests[1].Uri.Query));
        Assert.Equal(3, result.Articles.Length);
    }

    /// <summary>同名步骤按任务名或前次系列排序。没有当前步骤的旧词条不借上次排序占优。</summary>
    [Theory]
    [InlineData("上一步", "新城", "previousSeries")]
    [InlineData(null, "新城", "previousSeries")]
    [InlineData("旧城", "旧城", "questTitle")]
    public async Task PriorSeriesOnlyBreaksTiesBetweenCurrentMatches(string? query, string page, string basis)
    {
        var handler = Responses();
        handler.Json(Wiki, """
            {"query":{"search":[{"title":"起点","snippet":"短篇 上一步"},
            {"title":"旧城","snippet":"长篇 查看石门"},{"title":"新城","snippet":"短篇 查看石门"}]}}
            """, configure: _ => handler.Json(Wiki, """{"parse":{"text":"<p>查看石门</p>"}}"""));
        using var http = new AdvisorHttp(handler);
        var input = new AdvisorInput("game", "goal", [1], Search: new GuideSearch(http),
            PreviousSiteMatch: new("起点", "短篇", "stepText", 1));
        var tools = new AdvisorTools(_settings, input);
        var messages = new List<object>();
        await tools.RespondAsync(Tool("site_search", new { stepText = "查看石门", query }), messages, default);
        var reply = JsonNode.Parse(JsonSerializer.Serialize(messages.Last()))!["content"]!.GetValue<string>();
        var result = JsonNode.Parse(reply)!;
        Assert.Equal(page, result["wikiTitle"]!.GetValue<string>());
        Assert.Equal(basis, result["basis"]!.GetValue<string>());
        Assert.Equal(2, result["stepCandidates"]!.GetValue<int>());
        Assert.NotNull(result["review"]);
        Assert.Contains("page=" + page, Uri.UnescapeDataString(handler.Requests[1].Uri.Query));
        Assert.Equal(3, handler.Requests.Count);
        var lookup = tools.Finish(new JsonObject()).Lookup!;
        Assert.Equal(new SiteMatch(page, null, basis, 2), lookup.Match);
        Assert.DoesNotContain(basis, JsonSerializer.Serialize(lookup));
    }

    /// <summary>命中上次词条时无需再推测系列，显式查单站时不套用同局标题。</summary>
    [Fact]
    public async Task ExplicitSiteDoesNotInheritRanking()
    {
        const string items = """
            {"query":{"search":[{"title":"甲","snippet":"查看石门"},{"title":"乙","snippet":"查看石门"}]}}
            """;
        var handler = Responses().Json(Wiki, items);
        using var http = new AdvisorHttp(handler);
        var search = new GuideSearch(http);
        var request = new SiteQuery(StepText: "查看石门", Previous: new("乙", "短篇", "stepText", 1));
        var direct = await search.QuerySitesAsync(_settings, request with { Site = "bwiki" }, default);
        Assert.Equal("甲", direct.Articles[0].Source.Title);
        Assert.Single(handler.Requests);
        handler.Json(Wiki, items, configure: _ => handler.Json(Wiki, """{"parse":{"text":"<p>正文</p>"}}"""));
        var linked = await search.QuerySitesAsync(_settings, request, default);
        Assert.Equal("乙", linked.Match!.Title);
        Assert.Equal("previousTitle", linked.Match.Basis);
    }

    /// <summary>还原不同标点或错字处的原文，数字不同的步骤不能通过错字匹配。</summary>
    [Theory]
    [InlineData("前往「钟楼」", "1、前往钟楼", true)]
    [InlineData("前往任意村寨的石门", "3、前往任意村落的石门", true)]
    [InlineData("前往任意村寨的石门", "3、前往任意村寨的石门", false)]
    [InlineData("按顺序激活2个机关", "3、按顺序激活3个机关", false)]
    [InlineData("前往任意村寨的石门", "3、前往荒废村落的石门", false)]
    public void RelatedLinesKeepTheirOriginalWording(string label, string line, bool similar)
    {
        var content = JsonSerializer.Serialize(new[] { new { insert = line + "\n走左边\n4、完成" } });
        var hit = JsonSerializer.SerializeToElement(new { post = new
            { post_id = "7", subject = "路线", content = "导语", structured_content = content } });
        var article = ForumArticle.Parse(hit, label, (_, _) => null)!;
        Assert.Equal(similar ? line : null, article.RelatedLine);
        if (similar || line.Contains(label))
        {
            Assert.Contains("走左边", article.Source.Snippet);
            Assert.DoesNotContain("完成", article.Source.Snippet);
            Assert.Equal(!similar, article.Source.Snippet.Contains(label));
        }
        else Assert.Equal("导语", article.Source.Snippet);
    }

    /// <summary>同一站点按词条和系列搜到不同帖子。重复帖子只出现一次，某一查询失败仍能看其他来源。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuestAndSeriesPostsAreCombinedIndependently(bool failFirst)
    {
        var handler = Responses();
        const string quest = """{"retcode":0,"data":{"posts":[{"post":{"post_id":"11","subject":"小路","content":"查看石门"}}]}}""";
        const string series = """{"retcode":0,"data":{"posts":[{"post":{"post_id":"22","subject":"短篇","content":"查看石门"}}]}}""";
        handler.Json(Forum, quest, failFirst ? HttpStatusCode.BadGateway : HttpStatusCode.OK,
            configure: _ => handler.Json(Forum, series));
        using var http = new AdvisorHttp(handler);
        var found = await new GuideSearch(http).QuerySitesAsync(_settings, new(StepText: "查看石门"), default);
        Assert.Equal(failFirst ? "partial" : "ok", found.ForumStatus);
        Assert.Equal(failFirst ? 2 : 3, found.Articles.Length);
        Assert.Contains(found.Articles, a => a.Source.Url.EndsWith("/22"));
        Assert.Equal(!failFirst, found.Articles.Any(a => a.Source.Url.EndsWith("/11")));
    }

    /// <summary>系列与词条同名时只查一次。来自词条标题的敏感字符串不能用作新的检索词。</summary>
    [Theory]
    [InlineData("短篇")]
    [InlineData("token abc")]
    public async Task ForumKeywordsArePublicAndDistinct(string title)
    {
        var handler = Responses();
        var search = JsonSerializer.Serialize(new { query = new { search = new[] { new { title, snippet = "查看石门" } } } });
        handler.Json(Wiki, search, configure: _ => handler.Json(Wiki,
            """{"parse":{"text":"<h3 id=\"系列任务\"><a title=\"短篇\">短篇</a></h3>"}}"""));
        using var http = new AdvisorHttp(handler);
        await new GuideSearch(http).QuerySitesAsync(_settings, new(StepText: "查看石门"), default);
        var forum = Assert.Single(handler.Requests, r => r.Uri.AbsolutePath == Forum);
        Assert.Contains("keyword=短篇", Uri.UnescapeDataString(forum.Uri.Query));
    }

    /// <summary>一个站点失败不丢弃另一个站点的检索结果，不访问网页搜索。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneSiteMayFailIndependently(bool wikiFails)
    {
        var handler = Responses().Json(wikiFails ? Wiki : Forum, "{}", HttpStatusCode.Forbidden);
        using var http = new AdvisorHttp(handler);
        var result = await new GuideSearch(http).QuerySitesAsync(_settings, new("短篇", "查看石门"), default);
        Assert.Equal(wikiFails ? "unavailable" : "ok", result.WikiStatus);
        Assert.Equal(wikiFails ? "ok" : "unavailable", result.ForumStatus);
        var doc = Assert.Single(result.Articles);
        Assert.Contains("查看石门", (await doc.Read(default)).Body);
        Assert.All(handler.Requests, call => Assert.Contains(call.Uri.AbsolutePath, new[] { Wiki, Forum }));
    }

    /// <summary>只查指定站，过滤私有检索词、恶意项目名和无效参数，遵守取消。</summary>
    [Fact]
    public async Task NoExternalCallsForRejectedOrCancelledRequests()
    {
        var handler = Responses();
        using var http = new AdvisorHttp(handler);
        var search = new GuideSearch(http);
        await Assert.ThrowsAsync<ArgumentException>(() => search.QuerySitesAsync(_settings, new("safe", "token abc"), default));
        await Assert.ThrowsAsync<ArgumentException>(() => search.QuerySitesAsync(_settings, new("safe", Site: "unknown"), default));
        await Assert.ThrowsAsync<OperationCanceledException>(() => search.QuerySitesAsync(_settings, new("safe"), new(true)));
        _settings.WikiProject = "../other";
        _settings.ForumGameId = "7&override=1";
        var invalid = await search.QuerySitesAsync(_settings, new("safe"), default);
        Assert.Empty(invalid.Articles);
        Assert.Empty(handler.Requests);
        _settings.ForumGameId = "7";
        await search.QuerySitesAsync(_settings, new("短篇", Site: "miyoushe", Page: 2), default);
        Assert.Contains("page=2", Assert.Single(handler.Requests).Uri.Query);
        _settings.SearchEnabled = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => search.QuerySitesAsync(_settings, new("短篇"), default));
        Assert.Single(handler.Requests);
    }
}
