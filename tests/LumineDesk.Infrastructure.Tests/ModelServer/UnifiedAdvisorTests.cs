using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Infrastructure.Advisor;
using LumineDesk.Infrastructure.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LumineDesk.Infrastructure.Tests.ModelServer;

/// <summary>以虚构的桥梁任务回放站点、通用搜索、笔记和原始帧的完整调用链。</summary>
public sealed class UnifiedAdvisorTests
{
    /// <summary>仅在测试运行范围授权的帧。</summary>
    private sealed class History(Guid run) : IAdvisorHistory
    {
        /// <inheritdoc />
        public HistoryIndex Index { get; } = new(run.ToString("N"), new(0,null,null), new(0,null,null),
            new(0,null,null), new(0,null,null));
        /// <inheritdoc />
        public HistoryPage Read(HistoryRead request) => new(request.Kind, null, []);
    }

    /// <summary>用确定性数据验证不同工具不能借用对方的页面或图片编号。</summary>
    private sealed class Guides : IGuideSearch
    {
        /// <inheritdoc />
        public Task<GuideSource[]> FindAsync(SupervisorSettings options, GuideRequest request, CancellationToken token)
            => Task.FromResult<GuideSource[]>([new("Manual","https://guide.example/bridge","Read the map","FreeResearch")]);

        /// <inheritdoc />
        public Task<SiteResults> QuerySitesAsync(SupervisorSettings options, SiteQuery query, CancellationToken token)
            => Task.FromResult(new SiteResults([new(new("Bridge","https://wiki.example/bridge","","BWIKI"),
                _ => Task.FromResult(new GuidePage("1. Unlock the controls\nTake the lift\n2. Raise\nRaise the bridge\nGuide: Pull the lever\n\nOther step",
                    [new("lever", _ => Task.FromResult(new GuideImage("image/jpeg", [9,8,7])))])))], "ok","skipped",null));
    }

    /// <summary>替代远端。仅帧 7 已写入，其余编号必须返回缺失。</summary>
    private sealed class Frames : IFrameArchive
    {
        /// <summary>记录实际访问次数以检查越权请求没有触发读取。</summary>
        internal int Reads;
        /// <inheritdoc />
        public void Index(Guid run, int frameId, Guid requestId) => throw new IOException();
        /// <inheritdoc />
        public Task<IReadOnlyDictionary<int, byte[]>> ReadAsync(Guid run, int[] frameIds, CancellationToken token)
        {
            Reads++;
            return Task.FromResult<IReadOnlyDictionary<int, byte[]>>(new Dictionary<int, byte[]> { [7] = [9,8,7] });
        }
    }

    /// <summary>模拟模型网关的单个工具调用，返回发给下一轮的内容。</summary>
    private static async Task<string> Call(AdvisorTools tools, string name, object args)
    {
        var messages = new List<object>();
        var calls = new JsonArray(JsonSerializer.SerializeToNode(new
        {
            id="call", function=new { name, arguments=JsonSerializer.Serialize(args) },
        }));
        Assert.Null(await tools.RespondAsync(calls, messages, default));
        return JsonSerializer.Serialize(messages, AdvisorTools.Json);
    }

    /// <summary>联合选项保留独立选择的其他模式。临时笔记仍由模型主动调用。</summary>
    [Theory]
    [InlineData(SearchProvider.Unified, true, true)]
    [InlineData(SearchProvider.Community, true, false)]
    [InlineData(SearchProvider.Auto, false, true)]
    [InlineData(SearchProvider.Library, false, false)]
    public void ToolsAreScopedToMode(SearchProvider provider, bool sites, bool web)
    {
        var opt = new SupervisorSettings { Enabled=true, SearchEnabled=true, Provider=provider, WikiProject="demo" };
        var tools = new AdvisorTools(opt, new("game","goal",[1], Search:new Guides(), WorkingNotes:[]));
        var names = tools.Schemas().Select(s => s["function"]!["name"]!.ToString()).ToArray();
        Assert.Equal(sites, names.Contains("site_search"));
        Assert.Equal(web, names.Contains("web_search"));
        Assert.Contains("work_notes", names);
        Assert.DoesNotContain("archive_frames", names);
        Assert.Equal(names.Length,names.Distinct().Count());
    }

    /// <summary>书页正文与配图分开核实，新的网页检索不会抹掉选中的资料，跨步骤时允许显式修订。</summary>
    [Fact]
    public async Task PinEvidenceAndReviewAcrossSteps()
    {
        var options = new SupervisorSettings { Enabled=true,SearchEnabled=true,Provider=SearchProvider.Unified };
        var input = new AdvisorInput("game","travel",[1],Search:new Guides(),TrackedTask:"Raise the bridge",WorkingNotes:[]);
        var tools = new AdvisorTools(options, input);
        await Call(tools,"site_search",new { query="bridge",stepText=input.TrackedTask });
        await Call(tools,"site_read",new { sourceId=1 });
        Assert.Contains("Pull the lever",Assert.Single(tools.Finish(new()).Lookup!.Passages!).Text);
        Assert.Contains("Quote not",await Call(tools,"work_notes",new {op="set",key="route",kind="guide",sourceId=1,quote="Turn around"}));
        Assert.Contains("First open",await Call(tools,"work_notes",new {op="set",key="route",kind="guide",sourceId=1,imageId=1}));
        Assert.Null(tools.NoteChanges);
        await Call(tools,"site_read",new {sourceId=1,imageId=1});
        await Call(tools,"work_notes",new {op="set",key="route",kind="guide",sourceId=1,quote="Pull the lever",imageId=1,attach=true});
        Assert.Contains("Raise the bridge",Assert.Single(tools.NoteChanges!).BeforeQuote);
        await Call(tools,"web_search",new {query="bridge"});
        Assert.Equal(2,tools.Finish(new()).Sources!.Length);
        Assert.Contains("Use a site_search",await Call(tools,"site_read",new {sourceId=2}));
        Assert.Contains("Use a fetchable",await Call(tools,"web_fetch",new {sourceId=1}));
        Assert.Contains("Pull the lever",Assert.Single(tools.Finish(new()).Lookup!.Passages!).Text);
        await Call(tools,"work_notes",new {op="set",key="dead-end",kind="failure",text="old road"});
        await Call(tools,"work_notes",new {op="set",key="east",kind="hypothesis",text="unverified"});
        var saved = tools.NoteChanges!;
        var next = new AdvisorTools(options,input with { WorkingNotes=saved,TrackedTask="Cross" });
        var content = new List<object>();
        next.Prefetch(content);
        var body=JsonSerializer.Serialize(content,AdvisorTools.Json);
        Assert.Contains("CQgH",body);
        Assert.Contains("https://wiki.example/bridge",body);
        Assert.Contains("Pull the lever",body);
        Assert.DoesNotContain("CQgH",JsonSerializer.Serialize(saved));
        await Call(next,"work_notes",new {op="set",key="east",kind="fact",text="bridge lifted"});
        Assert.Contains(next.NoteChanges!,e=>e.Kind=="fact");
        Assert.Contains(saved,e=>e.Kind=="hypothesis");
        await Call(next,"work_notes",new {op="delete",key="route"});
        Assert.DoesNotContain(next.NoteChanges!,e=>e.Kind=="guide");
        Assert.Empty(next.Finish(new()).Hint);
    }

    /// <summary>网关仅在工具结果给出链接时可识别，未完成、重复和非公开地址均忽略。</summary>
    [Fact]
    public async Task HostedSourcesAndLinkedModelAreExplicit()
    {
        var handler=new StubHandler().Json("/v1/responses","""
            {"output":[{"type":"web_search_call","status":"completed","action":{"sources":[
            {"url":"https://first.example/page"},{"url":"https://first.example/page"},{"url":"http://localhost/"}
            ]}},{"type":"web_search_call","status":"incomplete","action":{"sources":[{"url":"https://bad.example"}]}}]}
            """);
        using var http=new AdvisorHttp(handler);
        var settings=new SupervisorSettings {Enabled=true,SearchEnabled=true,Model="vision",SearchModel="text-search",
            BaseUrl="https://local.example/v1",Provider=SearchProvider.Unified};
        var search=new GuideSearch(http);
        var one=Assert.Single(await search.FindAsync(settings,new("bridge",Route:"responses"),default));
        Assert.Equal("https://first.example/page",one.Url);
        var payload=Encoding.UTF8.GetString(handler.Requests.Last().Body);
        Assert.Contains("web_search_call.action.sources",payload);
        Assert.Contains("text-search",payload);
        handler.Json("/v1/chat/completions","""
            {"choices":[{"message":{"content":"[Bridge](https://a.example/guide) [x](file:///secret) [y](http://localhost/)"}}]}
            """);
        var two=Assert.Single(await search.FindAsync(settings,new("bridge",Route:"chat"),default));
        Assert.Equal("ChatLink",two.Via);
        Assert.Equal("https://a.example/guide",two.Url);
        Assert.DoesNotContain("image_url",Encoding.UTF8.GetString(handler.Requests.Last().Body));
        Assert.Equal("vision",settings.Model);
        settings.Provider=SearchProvider.Auto;
        await Assert.ThrowsAsync<ArgumentException>(()=>search.FindAsync(settings,new("bridge",Route:"chat"),default));
        Assert.Equal(2,handler.Requests.Count);
    }

    /// <summary>同号帧跨运行不能串图，等待帧不回退。原图不出现在工具文本中。</summary>
    [Fact]
    public async Task ArchiveFollowsObservationScope()
    {
        var a=Guid.NewGuid();
        var b=Guid.NewGuid();
        var store=new Frames();
        var tools=new AdvisorTools(new(){Enabled=true},new("g","goal",[1],new History(a),FrameId:10,GuideRuns:[a,b]),archive:store);
        await Call(tools,"archive_frames",new {run=Guid.NewGuid().ToString("N"),ids=new[]{7}});
        await Call(tools,"archive_frames",new {ids=new[]{11}});
        Assert.Equal(0,store.Reads);
        var result=await Call(tools,"archive_frames",new {run=b.ToString("N"),ids=new[]{6,7}});
        Assert.Equal(1,store.Reads);
        Assert.Contains("frameId 7",result);
        Assert.Contains("CQgH",result);
        Assert.Contains("missing",result);
        Assert.DoesNotContain("frameId 6",result);
    }

    /// <summary>真实后台日志写入后，索引保留准确的请求编号，缺失记录和重复冲突不能错配。</summary>
    [Fact]
    public void LogIndexExcludesWaitAndConflicts()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var store=new SshFrameArchive(dir.FullName,"","","");
            var run=Guid.NewGuid();
            var rid=Guid.NewGuid();
            var path=Path.Combine(dir.FullName,"run.jsonl");
            var log=new JsonlRunLog(path,NullLogger<JsonlRunLog>.Instance,store);
            try
            {
                log.Submit(new JsonObject{["advisor_run_id"]=run.ToString("N"),["observation_index"]=0},1,null);
                log.Submit(new JsonObject{["advisor_run_id"]=run.ToString("N"),["observation_index"]=1,
                    ["transport_timing"]=new JsonObject{["request_id"]=rid.ToString("N")}},2,null);
            }
            finally { log.Close(); }
            Assert.Equal(2,store.Resolve(run,[1,2],default)[rid]);
            Assert.DoesNotContain("advisor_run_id",File.ReadAllText(path));
            store.Index(run,2,Guid.NewGuid());
            Assert.Empty(store.Resolve(run,[1,2],default));
        }
        finally {dir.Delete(true);}
    }
}
