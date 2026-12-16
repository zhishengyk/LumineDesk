using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Infrastructure.Advisor;

namespace LumineDesk.Infrastructure.Tests.ModelServer;

/// <summary>对同一模型在巡查、诊断和验证期间实际能读到的画面和可调用的工具做回归检查。</summary>
public sealed class AdvisorCycleTests
{
    /// <summary>各阶段都要核对身份。只有中继能读到暂停帧的写入坐标。</summary>
    [Theory]
    [InlineData(AdvisorPhase.Watch)]
    [InlineData(AdvisorPhase.Diagnose)]
    [InlineData(AdvisorPhase.Verify)]
    public void HeldObservationsCarryExactCoordinatesAndVisualIdentityGuidance(AdvisorPhase phase)
    {
        var run = Guid.NewGuid().ToString("N");
        var input = new AdvisorInput("Game", "goal", [1], new History(run: run), FrameId: 17721,
            Phase: phase, WaitRemainingSeconds: 25);
        var messages = new AdvisorTools(new SupervisorSettings(), input).CycleMessages();
        var prompt = JsonSerializer.SerializeToNode(messages[0], AdvisorTools.Json)!["content"]!.ToString();
        Assert.Contains("外形结构", prompt);
        Assert.Contains("实测交互", prompt);
        Assert.Contains("颜色只作状态", prompt);
        var frames = new FrameReferenceWriter();
        var options = new JsonSerializerOptions(AdvisorTools.Json) { Converters = { frames } };
        var wire = JsonSerializer.SerializeToNode(messages[^1], options)!["content"]!.AsArray().Last()!;
        Assert.Equal(run, wire["run"]!.ToString());
        Assert.Equal(17721, wire["frameId"]!.GetValue<int>());
        var direct = JsonSerializer.SerializeToNode(messages[^1], AdvisorTools.Json)!["content"]!.AsArray().Last()!;
        Assert.Null(direct["run"]);
        Assert.Null(direct["frameId"]);
        Assert.Equal("image_url", direct["type"]!.ToString());
    }

    /// <summary>远端暂停时引用真正见过的前一帧，实发输入后的对照不能被替换。</summary>
    [Theory]
    [InlineData(true, "none", true)]
    [InlineData(true, "idle", true)]
    [InlineData(true, "mouse", false)]
    [InlineData(true, "keys", false)]
    [InlineData(true, "wheel", false)]
    [InlineData(false, "none", false)]
    public async Task HeldRefreshUsesOnlyPreviouslyShownReference(bool relay, string kind, bool useKey)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var options = new SupervisorSettings { BaseUrl = "https://test.invalid/v1", Model = "test" };
            var config = Path.Combine(dir.FullName, "config");
            File.WriteAllText(config, "");
            File.WriteAllText(Path.Combine(dir.FullName, "FrameRelay.json"), JsonSerializer.Serialize(
                new { config, host = "test", root = "/frames", options.BaseUrl, options.Model }, AdvisorTools.Json));
            using var archive = relay ? SshFrameArchive.FromRelayProfile(dir.FullName) : null;
            var run = Guid.NewGuid().ToString("N");
            var history = new History(run: run);
            var id = 1;
            var input = new AdvisorInput("Game", "goal", [1], history, FrameId: id, Phase: AdvisorPhase.Diagnose,
                WaitRemainingSeconds: 60, Refresh: _ =>
                {
                    id += 22;
                    ExecutedBatch[]? actions = kind switch
                    {
                        "idle" => [new(id-1, 1, 2, [new(0, 0, 0, [])])],
                        "mouse" => [new(id-1, 1, 2, [new(9, 0, 0, []), new(-9, 0, 0, [])])],
                        "keys" => [new(id-1, 1, 2, [new(0, 0, 0, ["w"])])],
                        "wheel" => [new(id-1, 1, 2, [new(0, 0, 1, [])])],
                        _ => null,
                    };
                    history = new History(actions, run)
                    {
                        Comparison = new(new(id - 5, id - 5, [8]), 1, actions?.Length ?? 0, 0, 0, []),
                    };
                    return Task.FromResult(new AdvisorView([2], id, id, history, WaitRemainingSeconds: 10));
                });
            var tools = new AdvisorTools(options, input, archive: archive);
            var messages = tools.CycleMessages();
            foreach (var prior in new[] { 1, 23 })
            {
                await tools.RespondAsync(Call("current_frame", new { }), messages, default);
                var content = JsonSerializer.SerializeToNode(messages[^1], AdvisorTools.Json)!["content"]!.AsArray();
                Assert.Equal(useKey ? 1 : 2, content.Count(c => c!["type"]!.ToString() == "image_url"));
                if (useKey) Assert.Contains($"frameId={prior}。", content[0]!["text"]!.ToString());
            }
            if (relay)
            {
                var calls = Call("current_frame", new { });
                var read = Call("read_history", new { kind = "frames", ids = new[] { 11 }, count = 1 })[0]!.DeepClone();
                read["id"] = "history";
                calls.Add(read);
                await tools.RespondAsync(calls, messages, default);
                Assert.Equal(67, id);
                Assert.Contains("AQID", JsonSerializer.Serialize(messages[^1], AdvisorTools.Json));
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    /// <summary>复诊保留操作图与交还条件。普通记录、隐式建议、等待和非工具文本都无法放行。</summary>
    [Fact]
    public async Task OnlyExplicitHandoffWithEvidenceReleasesInput()
    {
        var options = new SupervisorSettings { Enabled = true, AllowTimedWait = true, AllowIntervention = true };
        var history = new History(run: Guid.NewGuid().ToString("N"));
        var input = new AdvisorInput("Game", "goal", [1], history, FrameId: 15, Phase: AdvisorPhase.Diagnose,
            Control: new(8, 0, "Gate open", 1, new(10, new("f"), "Light", 11, null), 12)
            { Before = new(10, 10, [3]), After = new(12, 12, [4]) },
            Intervene: (step, _) => Task.FromResult(new StepReceipt(new([7], 18, 18, history), 17)));
        var tools = new AdvisorTools(options, input);
        var messages = tools.CycleMessages();
        var context = JsonSerializer.Serialize(messages, AdvisorTools.Json);
        Assert.Contains("Gate open", context);
        Assert.Contains("frameId=10", context);
        Assert.Contains("frameId=12", context);
        Assert.DoesNotContain("连续移动、战斗", context);
        var definitions = tools.Schemas().Select(t => t["function"]!).ToDictionary(f => f["name"]!.ToString());
        Assert.Contains("click_at", definitions["game_step"].ToJsonString());
        foreach (var name in new[] { "record_observation", "send_to_lumine" })
            Assert.NotNull(definitions[name]["parameters"]!["properties"]!["releaseControl"]);
        var report = new { state = "waiting", evidence = "Gate", releaseControl = "Path clear" };
        Assert.Null(tools.Finish(JsonSerializer.SerializeToNode(report)!.AsObject()).ReleaseControl);
        Assert.Null(await tools.RespondAsync(Call("wait_in_game", new { seconds = 30, reason = "Look" }), messages, default));
        Assert.Null(await tools.RespondAsync(Call("send_to_lumine", new { message = "Walk", evidence = "Gate",
            expected = "Exit" }), messages, default));
        var keep = await tools.RespondAsync(Call("record_observation", new { state = "waiting", evidence = "Gate" }), messages, default);
        Assert.NotNull(keep);
        Assert.Null(keep.ReleaseControl);
        var finish = await tools.RespondAsync(Call("record_observation", report), messages, default);
        Assert.Equal("Path clear", finish!.ReleaseControl);
        var advice = await tools.RespondAsync(Call("send_to_lumine", new { message = "Walk", evidence = "Gate",
            releaseControl = "Path clear", expected = "Exit" }), messages, default);
        Assert.Equal("Path clear", advice!.ReleaseControl);
        Assert.Equal("Walk", advice.Hint);
    }

    /// <summary>逐步接管期间的短动作和重复取景保留交还条件及执行计数。</summary>
    [Fact]
    public async Task BurstIsOneRequestAndKeepsTheCurrentControlWindow()
    {
        var options = new SupervisorSettings { Enabled = true, AllowTimedWait = true, AllowIntervention = true };
        var run = Guid.NewGuid();
        var history = new History(run: run.ToString("N"));
        var calls = new List<GameStep>();
        var input = new AdvisorInput("Game", "goal", [1], history, FrameId: 10, Phase: AdvisorPhase.Diagnose,
            TrackedTask: "Pier", Intervene: (step, _) =>
            {
                calls.Add(step);
                var frame = 10 + calls.Count * 10;
                return Task.FromResult(new StepReceipt(new([7], frame, frame, history, HoldRemainingSeconds: 42),
                    step.Op == "begin" ? null : frame - 2));
            });
        var tools = new AdvisorTools(options, input);
        var messages = tools.CycleMessages();
        var begin = Call("game_step", new { op = "begin", expected = "Look", releaseWhen = "At pier" });
        var burst = Call("game_burst", new { actions = new object[] { new { op = "look", dx = 210 },
            new { op = "w", amount = 700 }, new { op = "double_space" } }, expected = "Across" });
        await tools.RespondAsync(begin, messages, default);
        await tools.RespondAsync(Call("game_step", new { op = "look", dx = 40, expected = "Path" }), messages, default);
        await tools.RespondAsync(burst, messages, default);
        var frames = new FrameReferenceWriter();
        JsonSerializer.Serialize(messages, new JsonSerializerOptions(AdvisorTools.Json) { Converters = { frames } });
        Assert.Equal((run, 40), frames.Latest!.Keyframe!.Value);
        Assert.Equal(3, calls.Count);
        Assert.Equal("burst", calls[^1].Op);
        Assert.Equal([new GameStep("look", Dx: 210), new("w", 700), new("double_space")], calls[^1].Actions!);
        var evidence = JsonNode.Parse(JsonSerializer.SerializeToNode(messages[^2], AdvisorTools.Json)!["content"]!.ToString())!;
        Assert.Equal("Pier", evidence["entryStep"]!.GetValue<string>());
        Assert.Equal("At pier", evidence["releaseWhen"]!.GetValue<string>());
        Assert.Equal(20, evidence["controlStartFrame"]!.GetValue<int>());
        Assert.Equal(2, evidence["executedBatches"]!.GetValue<int>());
        Assert.Equal(30, evidence["source"]!.GetValue<int>());
        Assert.Equal(38, evidence["executed"]!.GetValue<int>());
        Assert.Equal(40, evidence["frameId"]!.GetValue<int>());
        Assert.False(evidence["released"]!.GetValue<bool>());
        Assert.Equal(42, evidence["holdRemainingSeconds"]!.GetValue<double>());
        await tools.RespondAsync(Call("game_step", new { op = "begin", expected = "Check" }), messages, default);
        var next = JsonNode.Parse(JsonSerializer.SerializeToNode(messages[^2], AdvisorTools.Json)!["content"]!.ToString())!;
        Assert.Equal(20, next["controlStartFrame"]!.GetValue<int>());
        Assert.Equal(2, next["executedBatches"]!.GetValue<int>());
        Assert.Equal("At pier", next["releaseWhen"]!.GetValue<string>());
    }

    /// <summary>短动作受与单步相同的权限限制。不允许嵌套工具、混入其他参数或并行触发操作。</summary>
    [Fact]
    public async Task BurstRequiresAuthorizedSingleCallAndFlatActions()
    {
        var options = new SupervisorSettings { Enabled = true, AllowTimedWait = true, AllowIntervention = true };
        var input = new AdvisorInput("Game", "goal", [1], new History(), Phase: AdvisorPhase.Diagnose,
            Intervene: (_, _) => throw new Xunit.Sdk.XunitException("Unexpected input"));
        var valid = Call("game_burst", new { actions = new[] { new { op = "v" } }, expected = "Marker" });
        foreach (var disabled in new[] { input with { Phase = AdvisorPhase.Watch }, input with { Phase = AdvisorPhase.Verify },
                     input with { Phase = AdvisorPhase.Standalone }, input with { Resuming = true },
                     input with { Intervene = null }, input with { CanAppend = false } })
            await Assert.ThrowsAsync<JsonException>(() => new AdvisorTools(options, disabled).RespondAsync(valid, [], default));
        var tools = new AdvisorTools(options, input);
        await tools.RespondAsync(new JsonArray(valid[0]!.DeepClone(), valid[0]!.DeepClone()), [], default);
        await tools.RespondAsync(Call("game_burst", new { actions = Array.Empty<object>(), expected = "Marker" }), [], default);
        await tools.RespondAsync(Call("game_burst", new { actions = new[] { new { op = "w", actions = new[] { "v" } } },
            expected = "Marker" }), [], default);
        await tools.RespondAsync(Call("game_step", new { op = "burst", expected = "Marker" }), [], default);
        options.AllowTimedWait = false;
        await Assert.ThrowsAsync<JsonException>(() => tools.RespondAsync(valid, [], default));
        options.AllowTimedWait = true;
        options.AllowIntervention = false;
        await Assert.ThrowsAsync<JsonException>(() => tools.RespondAsync(valid, [], default));
    }

    /// <summary>一次接管中，单步目标不能覆盖交还条件。助手可以明确修订，拒绝的动作不改变计划。</summary>
    [Fact]
    public async Task InterventionKeepsTaskAndReleaseAcrossIntermediateActions()
    {
        var options = new SupervisorSettings { Enabled = true, AllowTimedWait = true, AllowIntervention = true };
        var history = new History();
        var input = new AdvisorInput("Game", "goal", [1], history, FrameId: 10, Phase: AdvisorPhase.Diagnose,
            ActiveTask: new("start", "Harbor", "Cliff", "Ship sails", "Journal", "run", 9), TrackedTask: "Dock",
            Intervene: (op, _) => Task.FromResult(new StepReceipt(new([7], 14, 2, history), null,
                op.Op == "click" ? "unconfirmed" : null)));
        var tools = new AdvisorTools(options, input);
        var messages = tools.CycleMessages();
        foreach (var (op, goal, revise, expectedRelease) in new[]
        {
            ("begin", "At pier", false, "At pier"),
            ("look", "Face east", false, "At pier"),
            ("begin", "Refresh view", false, "At pier"),
            ("click", "Leave", true, "At pier"),
            ("begin", "Board ship", true, "Board ship"),
            ("w", "On ramp", false, "Board ship"),
        })
        {
            await tools.RespondAsync(Call("game_step", new { op, expected = goal, releaseWhen = goal,
                reviseRelease = revise }), messages, default);
            var response = JsonSerializer.SerializeToNode(messages[^2], AdvisorTools.Json)!["content"]!.ToString();
            var result = JsonNode.Parse(response)!;
            Assert.Equal("Harbor", result["entryTask"]!.GetValue<string>());
            Assert.Equal("Dock", result["entryStep"]!.GetValue<string>());
            Assert.Equal(goal, result["expected"]!.GetValue<string>());
            Assert.Equal(expectedRelease, result["releaseWhen"]!.GetValue<string>());
        }
    }

    /// <summary>原始条件与试验结论彼此独立。改变事实重置达标标志，改变预测重启验证。</summary>
    [Fact]
    public async Task TestEvidenceDoesNotSetGoalStatus()
    {
        var options = new SupervisorSettings();
        var input = new AdvisorInput("Game", "goal", [1], FrameId: 10, Phase: AdvisorPhase.Watch);
        var first = await new AdvisorTools(options, input).RespondAsync(Call("record_observation", new
        {
            state = "waiting", evidence = "seen", board = new[] { new { id = "west", observed = "low", target = "high",
                check = "unmet", test = new { claim = "move", predict = "rises", status = "supported" } } }
        }), [], default);
        var item = Assert.Single(first!.Board!);
        Assert.Equal("unmet", item.Check);
        Assert.Equal("pending", item.Test!.Status);
        var next = input with { FrameId = 20, Board = first.Board, BoardHistory = first.BoardEdits };
        var changed = await new AdvisorTools(options, next).RespondAsync(Call("record_observation", new
        {
            state = "waiting", evidence = "seen", board = new[] { new { id = item.Id, observed = "middle",
                test = new { status = "supported", evidence = "rose one level" } } }
        }), [], default);
        var after = Assert.Single(changed!.Board!);
        Assert.Null(after.Check);
        Assert.Equal(new SceneTest("move", "rises", 10, "supported", "rose one level", 20), after.Test);
        var last = await new AdvisorTools(options, next with { FrameId = 30, Board = changed.Board }).RespondAsync(
            Call("record_observation", new { state = "waiting", evidence = "seen",
                board = new object[] { new { id = "west", check = "met", test = new { claim = "rotate" } },
                    new { id = "west", test = new { predict = "falls" } } } }), [], default);
        Assert.Equal(after.Test, last!.BoardEdits![0].Item.Test);
        Assert.Equal(new SceneTest("move", "falls", 30), last.Board![0].Test);
        Assert.Null(last.Board[0].Check);
    }

    /// <summary>同帧创建的不同对象不会按颜色合并。改名、折叠和显式合并后仍能按旧编号读回历史。</summary>
    [Fact]
    public async Task BoardHistoryFollowsConfirmedAliasesAndRespectsFrameBounds()
    {
        var options = new SupervisorSettings();
        var input = new AdvisorInput("Game", "goal", [1], FrameId: 10, Phase: AdvisorPhase.Watch);
        var first = await new AdvisorTools(options, input).RespondAsync(Call("record_observation", new
        {
            state = "waiting", evidence = "seen", board = new[] { new { id = "west", observed = "red" } }
        }), [], default);
        var id = Assert.Single(first!.Board!).Id;
        var second = await new AdvisorTools(options, input with { Board = first.Board, BoardHistory = first.BoardEdits })
            .RespondAsync(Call("record_observation", new { state = "waiting", evidence = "seen",
                board = new[] { new { id = "near", observed = "red" } } }), [], default);
        var alias = second!.Board![1].Id;
        Assert.NotEqual(id, alias);
        var next = input with { FrameId = 20, Board = second.Board, BoardHistory = [.. first.BoardEdits!, .. second.BoardEdits!] };
        var merged = await new AdvisorTools(options, next).RespondAsync(Call("record_observation", new
        {
            state = "waiting", evidence = "seen", board = new object[] { new { id, mergeFrom = new[] { alias } },
                new { id, name = "corner", observed = "unique-mark", mergeFrom = new[] { alias }, background = true } }
        }), [], default);
        var edit = Assert.Single(merged!.BoardEdits!);
        Assert.Equal("merge", edit.Kind);
        Assert.Equal(id, Assert.Single(merged.Board!).Id);
        var tools = new AdvisorTools(options, next with { Board = merged.Board, BoardHistory = [.. next.BoardHistory!, edit] });
        var msgs = tools.CycleMessages();
        var summary = JsonSerializer.Serialize(msgs, AdvisorTools.Json);
        Assert.Contains("corner", summary);
        Assert.DoesNotContain("unique-mark", summary);
        await tools.RespondAsync(Call("read_board", new { id = alias, fromFrame = 10, toFrame = 10 }), msgs, default);
        var record = JsonNode.Parse(JsonSerializer.SerializeToNode(msgs[^1], AdvisorTools.Json)!["content"]!.ToString())!;
        Assert.Equal("unique-mark", record["current"]!["observed"]!.ToString());
        Assert.Equal(2, record["history"]!.AsArray().Count);
        var revived = await tools.RespondAsync(Call("record_observation", new { state = "waiting", evidence = "seen",
            board = new[] { new { id = "west", background = false } } }), msgs, default);
        var current = Assert.Single(revived!.Board!);
        Assert.Equal(id, current.Id);
        Assert.False(current.Background);
    }

    /// <summary>对象局部编辑保留其他对象及其来源，执行结果来自执行通道而非建议。</summary>
    [Fact]
    public async Task ObjectUpdatesAndStepReceiptsAreScoped()
    {
        var options = new SupervisorSettings { Enabled = true, AllowTimedWait = true, AllowIntervention = true };
        var count = 0;
        var history = new History();
        var input = new AdvisorInput("Game", "goal", [1], history, FrameId: 10, CanAppend: true, Phase: AdvisorPhase.Diagnose,
            Board: [new("west", "high", 5), new("east", "low", 9)],
            Intervene: (op, _) => { count++; return Task.FromResult(new StepReceipt(new([7], 14, 2, history), 12)); });
        var tools = new AdvisorTools(options, input);
        var msgs = tools.CycleMessages();
        Assert.Contains("west", JsonSerializer.Serialize(msgs, AdvisorTools.Json));
        var call = Call("game_step", new { op = "f", expected = "Rise", lastResult = "East still low", releaseWhen = "Gate opens",
            objectId = "east", board = new[] { new { id = "east", target = "high" } } });
        await tools.RespondAsync(call, msgs, default);
        Assert.Equal(1, count);
        Assert.Contains("\"executed\":12", JsonSerializer.SerializeToNode(msgs[^2], AdvisorTools.Json)!["content"]!.ToString());
        Assert.Contains("\"lastResult\":\"East still low\"", JsonSerializer.SerializeToNode(msgs[^2], AdvisorTools.Json)!["content"]!.ToString());
        Assert.Contains("\"releaseWhen\":\"Gate opens\"", JsonSerializer.SerializeToNode(msgs[^2], AdvisorTools.Json)!["content"]!.ToString());
        await tools.RespondAsync(Call("game_step", new { op = "begin", expected = "Check" }), msgs, default);
        Assert.Contains("\"releaseWhen\":\"Gate opens\"", JsonSerializer.SerializeToNode(msgs[^2], AdvisorTools.Json)!["content"]!.ToString());
        var done = await tools.RespondAsync(Call("record_observation", new { state = "progress", evidence = "Raised",
            goalChange = "East rises", board = new[] { new { id = "east", observed = "high" } } }), msgs, default);
        Assert.Equal([new SceneObject("west", "high", 5), new SceneObject("east", "high", 14, "high")], done!.Board);
        var linked = Assert.Single(done.BoardEdits!, e => e.Kind == "input");
        Assert.Equal("east", linked.Item.Id);
        Assert.Null(linked.Item.Check);
        Assert.Equal(10, linked.Receipt!.Source);
        Assert.Equal(12, linked.Receipt.Executed);
        Assert.Equal(14, linked.Frame);
        foreach (var disabled in new[] { input with { Phase = AdvisorPhase.Watch }, input with { Phase = AdvisorPhase.Verify },
                     input with { Intervene = null }, input with { CanAppend = false } })
            await Assert.ThrowsAsync<JsonException>(() => new AdvisorTools(options, disabled).RespondAsync(call, [], default));
        options.AllowIntervention = false;
        await Assert.ThrowsAsync<JsonException>(() => tools.RespondAsync(call, [], default));
        Assert.Equal(2, count);
    }

    /// <summary>带有一张确切原图的只读运行。</summary>
    private sealed class History(ExecutedBatch[]? actions = null, string run = "run") : IAdvisorHistory
    {
        /// <inheritdoc />
        public MotionComparison? Comparison { get; set; }

        /// <inheritdoc />
        public HistoryIndex Index { get; } = new(run, new(actions?.Length ?? 0, actions?.Last().Id, actions?.First().Id), new(0,null,null),
            new(0,null,null), new(1,11,11));

        /// <inheritdoc />
        public HistoryPage Read(HistoryRead request) => request switch
        {
            { Kind: "frames", Ids: [11] } => new("frames", null, [], Frames: [new(11, 10, [1,2,3])]),
            { Kind: "frames", Ids: [53] } => new("frames", null, [], Frames: [new(53, 18, [10,11,12])]),
            { Kind: "frames", Ids: [5] } => new("frames", null, [], Frames: [new(5, 5, [7,8,9])]),
            { Kind: "actions" } => new("actions", null, [], Actions: actions),
            _ => new(request.Kind, null, []),
        };
    }

    /// <summary>构造带旧推断和真实画面索引的独立会话。</summary>
    private static AdvisorTools Tools(AdvisorPhase phase, bool canAppend = true)
    {
        var history = new History();
        var input = new AdvisorInput("Game", "cross the river", [4,5,6], history, FrameId: 96, At: 25,
            TrackedTask: "Find the boat", CanAppend: canAppend,
            PreviousObservation: new("", "STALE-EVIDENCE", "", "", "", "", "blocked", 10, 11, "run"),
            LastDelivery: phase == AdvisorPhase.Verify
                ? new("", "", "", "Pull lever", "Bridge rises", "pending", "attempt", 10, 11, "run") : null,
            StepDeliveries: phase == AdvisorPhase.Verify ? 1 : 0,
            TaskStart: new(1, 1, "STALE-ORIGIN", "STALE-CHANGE"), StepMemory: "STALE-PLAN",
            SessionMemory: "STALE-SESSION", PreviousTask: new("Find the dock", "run", 3),
            WorkingNotes: [new("note", "hypothesis", "STALE-NOTE", "Step", 8)],
            Refresh: _ => Task.FromResult(new AdvisorView([9], 97, 26, history)),
            RefreshWithHold: (_,_) => throw new InvalidOperationException(), Phase: phase,
            ClosestEarlierView: new(2, 5, 20, 8, "STALE-SIMILAR", null, null, null, null),
            ReportedStall: new(10, 9, "Repeated lever pulls without a raised bridge"));
        return new(new SupervisorSettings { Enabled = true, AllowTimedWait = true }, input);
    }

    /// <summary>模拟一次单独的模型工具调用。</summary>
    private static JsonArray Call(string name, object args) => new(new JsonObject
    {
        ["id"] = "call",
        ["function"] = new JsonObject { ["name"] = name, ["arguments"] = JsonSerializer.Serialize(args) },
    });

    /// <summary>巡查只允许读历史和刷新，不能直接暂停、交接、改笔记或发起检索。</summary>
    [Fact]
    public async Task WatchingCannotIntervene()
    {
        var tools = Tools(AdvisorPhase.Watch);
        var schemas = tools.Schemas().ToArray();
        Assert.Equal(["read_history", "read_context", "current_frame", "record_observation"],
            schemas.Select(n => n["function"]!["name"]!.GetValue<string>()).ToArray());
        Assert.DoesNotContain("holdSeconds", JsonSerializer.Serialize(schemas));
        var report = tools.Finish(new() { ["state"] = "waiting", ["reviewOnInput"] = new JsonObject() }, observe: true);
        Assert.Null(report.ReviewOnInput);
        Assert.Empty(report.Hint);
        Assert.False(report.RequestDiagnosis);
        var payload = JsonSerializer.Serialize(tools.CycleMessages(), AdvisorTools.Json);
        Assert.Contains("BwgJ", payload);
        Assert.DoesNotContain("Repeated lever pulls", payload);
        Assert.Equal(15d, report.NextObservationSeconds);
        Assert.Equal(2d, tools.Finish(new() { ["nextObservationSeconds"] = 2 }).NextObservationSeconds);
        await Assert.ThrowsAsync<JsonException>(() => tools.RespondAsync(Call("send_to_lumine",
            new { message = "Intervene", evidence = "late", expected = "open" }), [], default));
    }

    /// <summary>一次明确的画面要求成为待验证目标，助手后续核对时原始依据不被移动或其他观察替换。</summary>
    [Fact]
    public async Task PendingGoalKeepsOriginalEvidenceUntilExplicitlyReplaced()
    {
        var watch = Tools(AdvisorPhase.Watch);
        var set = await watch.RespondAsync(Call("record_observation", new
        {
            state = "waiting", evidence = "On-screen prompt",
            pendingGoal = new { action = "set", objective = "Choose destination", expected = "Route active", actual = "Menu closed" },
        }), [], default);
        var goal = new PendingGoal("Choose destination", 96, "On-screen prompt", "Route active", 96, "Menu closed");
        Assert.Equal(goal, set!.GoalUpdate);
        Assert.False(set.RequestDiagnosis);
        Assert.Empty(set.Hint);
        var next = new AdvisorTools(new(), new("Game", "goal", [7], FrameId: 127,
            TrackedTask: "Another step", Phase: AdvisorPhase.Watch, PendingGoal: goal));
        Assert.Null(next.Finish(new() { ["state"] = "waiting" }, observe: true).GoalUpdate);
        var changed = await next.RespondAsync(Call("record_observation", new
        {
            state = "blocked", evidence = "Only moved", pendingGoal = new { action = "update", actual = "Still no route" },
        }), [], default);
        Assert.Equal(goal with { Actual = "Still no route", CheckedFrameId = 127 }, changed!.GoalUpdate);
        Assert.True(changed.RequestDiagnosis);
        Assert.Empty(changed.Hint);
        var replaced = await next.RespondAsync(Call("record_observation", new
        {
            state = "waiting", evidence = "New prompt",
            pendingGoal = new { action = "replace", objective = "Find ferryman", expected = "Boat arrives", actual = "Empty dock" },
        }), [], default);
        Assert.Equal(new PendingGoal("Find ferryman", 127, "New prompt", "Boat arrives", 127, "Empty dock"),
            replaced!.GoalUpdate);
    }

    /// <summary>核对目标贯穿巡查、诊断、验证和刷新。关闭目标不会让任何阶段自动请求诊断。</summary>
    [Theory]
    [InlineData(AdvisorPhase.Watch, "complete", "completed")]
    [InlineData(AdvisorPhase.Diagnose, "dismiss", "obsolete")]
    [InlineData(AdvisorPhase.Verify, "complete", "completed")]
    public async Task PendingGoalCanBeResolvedInEachPhase(AdvisorPhase phase, string action, string status)
    {
        var history = new History([new(12, 12, 13, [new(0, 0, 0, ["z"])])]);
        var prior = new PendingGoal("Visit dock", 11, "A sign", "At dock", 11, "Still walking");
        var input = new AdvisorInput("Game", "goal", [1], history, FrameId: 17, At: 17, PendingGoal: prior,
            Phase: phase, Refresh: _ => Task.FromResult(new AdvisorView([2], 18, 18, history)));
        var tools = new AdvisorTools(new(), input);
        var schemas = tools.Schemas().ToArray();
        var report = schemas.Single(n => n["function"]!["name"]!.ToString() == "record_observation");
        Assert.Contains("pendingGoal", report.ToJsonString());
        var messages = tools.CycleMessages();
        await tools.RespondAsync(Call("current_frame", new { }), messages, default);
        foreach (var message in new[] { messages[1], messages[^1] })
        {
            var body = JsonSerializer.Serialize(message, AdvisorTools.Json);
            Assert.Contains("Still walking", body);
            Assert.Contains("sincePending", body);
        }
        var done = await tools.RespondAsync(Call("record_observation", new
        {
            state = "waiting", outcome = "unknown", evidence = "Updated", pendingGoal = new { action, actual = "Arrived" },
        }), messages, default);
        Assert.Equal(prior with { Actual = "Arrived", CheckedFrameId = 18, Status = status }, done!.GoalUpdate);
        Assert.False(done.RequestDiagnosis);
        Assert.Empty(done.Hint);
    }

    /// <summary>新任务需要来源证据。换线时不能通过改名或普通 JSON 静默覆盖先前任务。</summary>
    [Fact]
    public async Task FocusRequiresAnExplicitSupportedAction()
    {
        var tools = Tools(AdvisorPhase.Watch);
        var start = new { action = "start", name = "Harbor", finishWhen = "Boat returned", evidence = "Journal" };
        var args = new { state = "waiting", evidence = "Journal", focusUpdate = start,
            taskUpdate = new { stepText = "Dock", reason = "Tracker" } };
        var data = JsonSerializer.SerializeToNode(args)!.AsObject();
        Assert.Null(tools.Finish(data).FocusUpdate);
        var first = await tools.RespondAsync(Call("record_observation", args), [], default);
        var focus = new TaskFocus("start", "Harbor", "Dock", "Boat returned", "Journal", "run", 96);
        Assert.Equal(focus, first!.FocusUpdate);
        Assert.Empty(first.Hint);
        var next = new AdvisorTools(new(), new("Game", "goal", [1], new History(), FrameId: 99,
            TrackedTask: "Other quest", Phase: AdvisorPhase.Diagnose, ActiveTask: focus));
        Assert.Null(next.Finish(data, observe: true).FocusUpdate);
        data["focusUpdate"] = JsonNode.Parse("""{"action":"release","evidence":"Wrong tracker, return to Harbor"}""");
        Assert.Null(next.Finish(data, observe: true).FocusUpdate);
        data["focusUpdate"] = JsonNode.Parse("""{"action":"abandon_unavailable","evidence":" "}""");
        Assert.Null(next.Finish(data, observe: true).FocusUpdate);
        data["focusUpdate"] = JsonNode.Parse("""{"action":"advance","name":"Other","checkpoint":"Shop","evidence":"New text"}""");
        Assert.Null(next.Finish(data, observe: true).FocusUpdate);
        var correction = await next.RespondAsync(Call("send_to_lumine", new
        {
            message = "Go to pier", expected = "Pier", evidence = "Reached dock",
            focusUpdate = new { action = "advance", evidence = "Proposed plan" },
        }), [], default);
        Assert.Null(correction!.FocusUpdate);
        Assert.Equal("Go to pier", correction.Hint);
        var reply = await next.RespondAsync(Call("record_observation", new
        {
            state = "waiting", evidence = "Reached dock", taskUpdate = new { stepText = "Pier", reason = "Tracker" },
            focusUpdate = new { action = "advance", evidence = "Next objective" },
        }), [], default);
        Assert.Equal(focus with { Action = "advance", Checkpoint = "Pier", Evidence = "Next objective", FrameId = 99 },
            reply!.FocusUpdate);
        Assert.Empty(reply.Hint);
    }

    /// <summary>在剧情中启动时可确认归属，直到看到追踪再记录进度。</summary>
    [Fact]
    public void DialogueCanEstablishTaskBeforeTheTrackerAppears()
    {
        var watch = new AdvisorTools(new(), new("Game", "goal", [1], new History(), FrameId: 96,
            TrackedTask: "", Phase: AdvisorPhase.Watch));
        var scene = JsonNode.Parse("""
            {"state":"waiting","evidence":"Harbor scene",
            "focusUpdate":{"action":"start","name":"Boat","finishWhen":"Arrive","evidence":"Boat story title"}}
            """)!.AsObject();
        var focus = watch.Finish(scene, observe: true).FocusUpdate;
        Assert.Equal(new TaskFocus("start", "Boat", "", "Arrive", "Boat story title", "run", 96), focus);
        var next = new AdvisorTools(new(), new("Game", "goal", [1], Phase: AdvisorPhase.Watch, ActiveTask: focus));
        scene["focusUpdate"] = JsonNode.Parse("""{"action":"advance","evidence":"Next"}""");
        Assert.Null(next.Finish(scene, observe: true).FocusUpdate);
        scene["taskUpdate"] = JsonNode.Parse("""{"stepText":"Board ferry","reason":"Tracker"}""");
        var result = next.Finish(scene, observe: true);
        Assert.Equal("Board ferry", result.FocusUpdate!.Checkpoint);
        Assert.Equal("Boat", result.FocusUpdate.Name);
    }

    /// <summary>缺失依据时不写入任务线，仍能正常诊断偏离和记录观察。</summary>
    [Fact]
    public void IncompleteTaskFocusDoesNotDiscardTheObservation()
    {
        var watch = new AdvisorTools(new(), new("Game", "goal", [1], Phase: AdvisorPhase.Watch));
        var report = JsonNode.Parse("""
            {"state":"blocked","evidence":"Wrong route",
            "focusUpdate":{"action":"start","name":"Boat","finishWhen":"Arrive"}}
            """)!.AsObject();
        var result = watch.Finish(report, observe: true);
        Assert.True(result.RequestDiagnosis);
        Assert.Null(result.FocusUpdate);
        Assert.Equal("Wrong route", result.Evidence);
        report["focusUpdate"] = "malformed";
        Assert.True(watch.Finish(report, observe: true).RequestDiagnosis);
    }

    /// <summary>旧任务跨局待复核，刷新画面仍会看见。单步结束不能隐式替换或结清它。</summary>
    [Theory]
    [InlineData(AdvisorPhase.Watch, "complete")]
    [InlineData(AdvisorPhase.Diagnose, "abandon_wrong_identity")]
    [InlineData(AdvisorPhase.Watch, "abandon_on_user_request")]
    [InlineData(AdvisorPhase.Verify, "abandon_unavailable")]
    [InlineData(AdvisorPhase.Verify, "complete")]
    public async Task FocusIsVisibleAcrossReviewsAndRequiresSeparateCompletion(AdvisorPhase phase, string close)
    {
        var focus = new TaskFocus("advance", "Lost boat", "Climb tower", "Beacon lit", "Journal", "earlier", 5);
        var input = new AdvisorInput("Game", "goal", [1], new History(), FrameId: 8, TrackedTask: "Detour",
            ActiveTask: focus, Phase: phase, Refresh: _ => Task.FromResult(new AdvisorView([2], 9, 9, new History())));
        var tools = new AdvisorTools(new(), input);
        var messages = tools.CycleMessages();
        await tools.RespondAsync(Call("current_frame", new { }), messages, default);
        foreach (var message in new[] { messages[1], messages[^1] })
        {
            var body = JsonSerializer.Serialize(message, AdvisorTools.Json);
            Assert.Contains("Lost boat", body);
            Assert.Contains("Climb tower", body);
            Assert.Contains("Beacon lit", body);
        }
        var result = await tools.RespondAsync(Call("record_observation", new
        {
            state = "complete", evidence = "Arrived", goalChange = "At tower",
            taskUpdate = new { stepText = "", reason = "Done" },
        }), [], default);
        Assert.Null(result!.FocusUpdate);
        var done = await tools.RespondAsync(Call("record_observation", new
        {
            state = "waiting", evidence = "Result", focusUpdate = new { action = close, evidence = "Journal entry" },
        }), [], default);
        Assert.Equal(focus with { Action = close, Evidence = "Journal entry", Run = "run", FrameId = 9 }, done!.FocusUpdate);
    }

    /// <summary>只有通过有效报告工具才能维护目标，独立模式、未展示的帧和不完整报告均不写入。</summary>
    [Fact]
    public async Task GoalEditsPreserveToolBoundaries()
    {
        var args = new JsonObject
        {
            ["evidence"] = "Dock", ["pendingGoal"] = new JsonObject
            {
                ["action"] = "set", ["objective"] = "Leave", ["actual"] = "On shore", ["expected"] = "Sailing",
            },
        };
        var watch = Tools(AdvisorPhase.Watch);
        Assert.Null(watch.Finish(args).GoalUpdate);
        var single = Tools(AdvisorPhase.Standalone);
        Assert.Null(single.Finish(args, observe: true).GoalUpdate);
        Assert.DoesNotContain("pendingGoal", JsonSerializer.Serialize(single.Schemas()));
        args["pendingGoal"]!["sourceFrameId"] = 999;
        Assert.Null(watch.Finish(args, observe: true).GoalUpdate);
        args["pendingGoal"]!["sourceFrameId"] = 11;
        Assert.Equal(11, watch.Finish(args, observe: true).GoalUpdate?.SourceFrameId);
        args["pendingGoal"]!["expected"] = "";
        args["state"] = "blocked";
        var blocked = watch.Finish(args, observe: true);
        Assert.Null(blocked.GoalUpdate);
        Assert.True(blocked.RequestDiagnosis);
        var diagnose = Tools(AdvisorPhase.Diagnose);
        args["message"] = "Go to dock";
        args["expected"] = "Reach dock";
        Assert.Throws<ArgumentException>(() => diagnose.Finish(args, send: true));
        var sent = await diagnose.RespondAsync(Call("send_to_lumine", new
        {
            message = "Go to dock", evidence = "Bridge raised", expected = "Reach dock",
            pendingGoal = new { action = "set", objective = "Board ship", actual = "On bridge", expected = "On ship" },
        }), [], default);
        Assert.Equal("Go to dock", sent!.Hint);
        Assert.Equal("Reach dock", sent.Expected);
        Assert.Equal("On ship", sent.GoalUpdate!.Expected);
    }

    /// <summary>步骤换掉后仍统计从提示出现以来的已完成输入，排除提示前的长按和晚到批次。</summary>
    [Fact]
    public void PendingInputsSpanStepsWithoutChangingTheCurrentStepCounts()
    {
        var history = new History([
            new(8, 8, 10, [new(0, 0, 0, ["late"])]),
            new(7, 7, null, [new(0, 0, 0, ["unconfirmed"])]),
            new(6, 6, 6.5, [new(0, 0, 0, ["b"])]),
            new(5, 5, 5.5, [new(0, 0, 0, ["a"])]),
            new(4, 4, 4.5, [new(0, 0, 0, ["c"])], RetainedKeys: ["c"]),
            new(3, 3, 3.5, [new(0, 0, 0, ["c"])], RetainedKeys: ["c"]),
        ]);
        var input = new AdvisorInput("Game", "goal", [1], history, FrameId: 9, At: 9, TaskStart: new(6, 6, ""),
            PendingGoal: new("Open", 4, "Prompt", "Dialog", 5, "Moving"));
        var row = JsonSerializer.SerializeToNode(InputOverview.Collect(input), AdvisorTools.Json)!;
        Assert.Equal(1, row["batches"]!.GetValue<int>());
        Assert.Null(row["keyDowns"]!["a"]);
        var pending = row["sincePending"]!;
        Assert.Equal(3, pending["batches"]!.GetValue<int>());
        Assert.Equal(["a","b"], pending["keyDowns"]!.AsObject().Select(p => p.Key).Order().ToArray());
    }

    /// <summary>送达状态保留在最初和刷新的画面上。已丢弃方案不会变成核验对象。</summary>
    [Theory]
    [InlineData("notSent")]
    [InlineData("unconfirmed")]
    public async Task HandoffStatusSurvivesIndependentObservationAndRefresh(string status)
    {
        var history = new History();
        var input = new AdvisorInput("Game", "goal", [4], history, FrameId: 19,
            PreviousObservation: new("", "", "STALE-INSTRUCTION", "", "", "", "undelivered", 9, 12, "run"),
            Refresh: _ => Task.FromResult(new AdvisorView([5], 20, 26, history)), Phase: AdvisorPhase.Watch,
            LastHandoff: new("A", 8, 12, status, "No receipt"));
        var tools = new AdvisorTools(new(), input);
        var messages = tools.CycleMessages();
        var initial = JsonSerializer.Serialize(messages, AdvisorTools.Json);
        Assert.Contains(status, initial);
        Assert.DoesNotContain("STALE-INSTRUCTION", initial);
        Assert.DoesNotContain("completedBatches", initial);
        await tools.RespondAsync(Call("current_frame", new { }), messages, default);
        Assert.Contains(status, JsonSerializer.Serialize(messages[^1], AdvisorTools.Json));
        Assert.Empty(tools.Finish(new() { ["state"] = "waiting" }, observe: true).Hint);
    }

    /// <summary>经授权的局部成功可显式接续诊断，完成和无回执的报告不触发。</summary>
    [Theory]
    [InlineData(true, "progress", "success", true, true)]
    [InlineData(false, "progress", "success", true, false)]
    [InlineData(true, "complete", "success", true, false)]
    [InlineData(true, "progress", "unknown", true, false)]
    [InlineData(true, "progress", "success", false, false)]
    public void ContinueFromVerifiedSubstep(bool enabled, string state, string outcome, bool follow, bool next)
    {
        var input = new AdvisorInput("Game", "cross river", [1], new History(), FrameId: 96, At: 25,
            TrackedTask: "gate", CanAppend: true, StepDeliveries: 1, Phase: AdvisorPhase.Verify,
            LastDelivery: new("", "", "", "Pull lever", "Bridge rises", "pending", "attempt", 10, 11, "run"));
        var options = new SupervisorSettings { Enabled = true, AllowTimedWait = true, AllowIntervention = enabled };
        var report = new JsonObject
        {
            ["state"] = state, ["goalChange"] = "Bridge raised", ["outcome"] = outcome,
            ["evidence"] = "Bridge raised, still beside the lever", ["continueHelp"] = follow,
        };
        Assert.Equal(next, new AdvisorTools(options, input).Finish(report, observe: true).RequestDiagnosis);
    }

    /// <summary>暂停请求与诊断绑定。关闭等待、缺少交接权限或未主动要求时保留实时观察。</summary>
    [Theory]
    [InlineData(AdvisorPhase.Watch, true, true)]
    [InlineData(AdvisorPhase.Verify, true, true)]
    [InlineData(AdvisorPhase.Watch, false, false)]
    [InlineData(AdvisorPhase.Diagnose, true, false)]
    public void OnlyObservationCanRequestPausedDiagnosis(AdvisorPhase phase, bool append, bool available)
    {
        var tools = Tools(phase, append);
        Assert.Equal(available, JsonSerializer.Serialize(tools.Schemas()).Contains("pauseForDiagnosis"));
        var data = new JsonObject { ["state"] = "blocked", ["evidence"] = "gate still locked", ["outcome"] = "failed" };
        Assert.False(tools.Finish(data, observe: true).PauseForDiagnosis);
        data["pauseForDiagnosis"] = true;
        Assert.Equal(available, tools.Finish(data, observe: true).PauseForDiagnosis);
        var disabled = new AdvisorTools(new SupervisorSettings { Enabled = true, AllowTimedWait = false },
            new AdvisorInput("Game", "gate", [1], Phase: phase, Refresh: _ => throw new InvalidOperationException(),
                RefreshWithHold: (_, _) => throw new InvalidOperationException()));
        Assert.DoesNotContain("pauseForDiagnosis", JsonSerializer.Serialize(disabled.Schemas()));
        Assert.False(disabled.Finish(data, observe: true).PauseForDiagnosis);
    }

    /// <summary>观察需要现场依据。复查还须判定失败，未知结果继续核验。</summary>
    [Theory]
    [InlineData(AdvisorPhase.Watch, "blocked", "", "unknown", false)]
    [InlineData(AdvisorPhase.Watch, "blocked", "wall", "unknown", true)]
    [InlineData(AdvisorPhase.Verify, "blocked", "wall", "unknown", false)]
    [InlineData(AdvisorPhase.Verify, "blocked", "wall", "failed", true)]
    [InlineData(AdvisorPhase.Verify, "waiting", "moving", "success", false)]
    [InlineData(AdvisorPhase.Diagnose, "blocked", "wall", "unknown", false)]
    public void DiagnosisRequiresEvidence(AdvisorPhase phase, string state, string evidence, string outcome, bool requested)
    {
        var tools = Tools(phase);
        var result = tools.Finish(new() { ["state"] = state, ["evidence"] = evidence, ["outcome"] = outcome,
            ["pauseForDiagnosis"] = true }, observe: true);
        Assert.Equal(requested, result.RequestDiagnosis);
        Assert.Equal(requested, result.PauseForDiagnosis);
        Assert.Empty(result.Hint);
        if (phase != AdvisorPhase.Verify) return;
        Assert.Equal(outcome, result.Outcome);
        Assert.DoesNotContain(tools.Schemas(), n => n["function"]!["name"]!.ToString() == "send_to_lumine");
        var payload = JsonSerializer.Serialize(tools.CycleMessages(), AdvisorTools.Json);
        Assert.Contains("Pull lever", payload);
        Assert.Contains("Bridge rises", payload);
        Assert.Contains("completedBatches", payload);
        Assert.Contains("Repeated lever pulls", payload);
        Assert.DoesNotContain("BwgJ", payload);
        Assert.Contains("CgsM", payload);
        Assert.True(payload.IndexOf("AQID", StringComparison.Ordinal) < payload.IndexOf("CgsM", StringComparison.Ordinal));
        Assert.True(payload.IndexOf("CgsM", StringComparison.Ordinal) < payload.IndexOf("BAUG", StringComparison.Ordinal));
    }

    /// <summary>初始和刷新都无旧结论，按需读取能取回原始来源和记忆。两幅现场图按时间排列。</summary>
    [Fact]
    public async Task DiagnosisSeparatesHistoryFromLiveViews()
    {
        var tools = Tools(AdvisorPhase.Diagnose);
        var messages = tools.CycleMessages();
        var payload = JsonSerializer.Serialize(messages, AdvisorTools.Json);
        Assert.Contains("cross the river", payload);
        Assert.Contains("Find the boat", payload);
        Assert.Contains("Find the dock", payload);
        Assert.Contains("Repeated lever pulls", payload);
        Assert.Contains("AQID", payload);
        Assert.True(payload.IndexOf("AQID", StringComparison.Ordinal) < payload.IndexOf("BAUG", StringComparison.Ordinal));
        await tools.RespondAsync(Call("current_frame", new { }), messages, default);
        Assert.DoesNotContain("STALE-", JsonSerializer.Serialize(messages, AdvisorTools.Json));
        foreach (var part in new[] { "origin", "notes", "attempts" })
            await tools.RespondAsync(Call("read_context", new { part }), messages, default);
        payload = JsonSerializer.Serialize(messages, AdvisorTools.Json);
        Assert.Contains("STALE-ORIGIN", payload);
        Assert.Contains("STALE-PLAN", payload);
        Assert.Contains("STALE-EVIDENCE", payload);
    }

    /// <summary>长按跨批次不中断，同批次松开重按，滚轮正反向和取图后才完成的批次分别处理。</summary>
    [Fact]
    public void SummarizeOnlyCompletedPressesAcrossThreeViews()
    {
        var history = new History([
            new(7, 7, 8, [new(0,0,0,["late"])]),
            new(6, 6, null, [new(0,0,0,["pending"])]),
            new(5, 5, 5.5, [new(0,0,0,["a"]), new(0,0,-1,[]), new(0,0,0,["a"])]),
            new(4, 4, 4.5, [new(0,0,0,["a"])], RetainedKeys: ["a"]),
            new(3, 3, 3.5, [new(0,0,2,["a"])], RetainedKeys: ["a"]),
            new(2, 2, 2.5, [new(0,0,0,["a"])], RetainedKeys: ["a"]),
            new(1, 1, 1.5, [new(0,0,0,["other"])]),
        ]);
        var input = new AdvisorInput("Game", "goal", [1], history, FrameId: 8, At: 7.5,
            TaskStart: new(2, 2, ""), PreviousObservation: new("", "", "", "", "", "", "", 4, 4, "run"),
            ClosestEarlierView: new(1, 3, 4.5, 4, "", null, null, null, null));
        var row = JsonSerializer.SerializeToNode(InputOverview.Collect(input), AdvisorTools.Json)!;
        Assert.Equal(4, row["batches"]!.GetValue<int>());
        Assert.Equal(2, row["keyDowns"]!["a"]!.GetValue<long>());
        Assert.Equal(1, row["sincePrevious"]!["a"]!.GetValue<long>());
        Assert.Equal(2, row["sinceSimilar"]!["WheelUp"]!.GetValue<long>());
        Assert.Null(row["sincePrevious"]!["WheelUp"]);
        Assert.Equal(1, row["sincePrevious"]!["WheelDown"]!.GetValue<long>());
        foreach (var key in new[] { "late", "pending", "other" }) Assert.Null(row["keyDowns"]![key]);
    }

    /// <summary>缺少预期或依据时保持本轮工具对话，只有完整交接才能产生游戏建议。</summary>
    [Fact]
    public async Task AdviceRequiresLiveEvidenceAndVisibleResult()
    {
        var tools = Tools(AdvisorPhase.Diagnose);
        var messages = tools.CycleMessages();
        Assert.Null(await tools.RespondAsync(Call("send_to_lumine", new { message = "Pull", evidence = "lever" }), messages, default));
        Assert.Null(await tools.RespondAsync(Call("send_to_lumine", new { message = "Pull", expected = "open" }), messages, default));
        var sent = await tools.RespondAsync(Call("send_to_lumine",
            new { message = "Pull", evidence = "lever", expected = "open" }), messages, default);
        Assert.Equal("Pull", sent?.Hint);
        Assert.Equal("open", sent?.Expected);
        Assert.DoesNotContain(Tools(AdvisorPhase.Diagnose, false).Schemas(),
            n => n["function"]!["name"]!.ToString() == "send_to_lumine");
    }
}
