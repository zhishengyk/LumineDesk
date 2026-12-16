using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>一次观察持有一套授权接口，搜索结果编号只在该轮内有效。</summary>
internal sealed partial class AdvisorTools(SupervisorSettings settings, AdvisorInput input, AdvisorTrace? trace = null,
    GuideLibrary? library = null, IGuideImageEncoder? guideEncoder = null, IFrameArchive? archive = null,
    SkillLibrary? skills = null)
{
    /// <summary>从查询贯穿到推理回执的单轮编号。</summary>
    private readonly string _turn = Guid.NewGuid().ToString("N");
    /// <summary>最近交给模型的观察编号。</summary>
    private int _frame = input.FrameId;

    /// <summary>仅从当前快照和已授权的同目标局生成检索范围，模型参数不能扩大它。</summary>
    internal object? SpatialScope => settings.SpatialMemory && _frame > 0 &&
        Guid.TryParseExact(input.History?.Index.Run, "N", out var run) && run != Guid.Empty
        ? new { run = run.ToString("N"), frameId = _frame,
            runs = input.GuideRuns?.Where(id => id != Guid.Empty).Select(id => id.ToString("N")).ToArray() ?? [] }
        : null;
    /// <summary>上一条已交给助手的暂停实拍。只引用已附图的编号，不缓存额外的 JPEG。</summary>
    private int? _heldReference = input.WaitRemainingSeconds > 0 && input.FrameId > 0 ? input.FrameId : null;
    /// <summary>同批工具显式取图的剩余暂停期，用单调时钟扣除后续搜索时间。</summary>
    private (long Started, double Seconds) _sampleHold;
    /// <summary>本轮开始时的游标，多次刷新后仍呈现一闪而过的提示。</summary>
    private readonly int _seen = input.History?.Index.Decisions.Count ?? 0;
    /// <summary>本轮最近一次实际发出的查询，检索刷新画面后同样生效。</summary>
    private GuideLookup? _lookup;
    /// <summary>把模型上轮记录的计划和实际交接回执分开，不自动把计划转成操作。</summary>
    private bool UnsentPlan => input.CanAppend &&
        input.PreviousObservation is { State: "blocked", TurnId: { } turn, Plan: { Length: > 0 } } &&
        input.LastDelivery?.TurnId != turn;
    /// <summary>用本步真实工具记录提示检索状态，不替模型选择查询或触发操作。</summary>
    internal string Review => "对照前后画面、固定地标和距离区分转镜头、接近和到达。画面重叠不代表到达。可查 task_changes。" +
        (UnsentPlan ? "上轮计划未交给 Lumine。要纠偏请单独调用 send_to_lumine。" : "") +
        (!CanSearch ? "" : IsLibrary ? LibraryReview : settings.Provider == SearchProvider.Unified ? CombinedReview :
         IsCommunity ? SiteReview : (_lookup ?? input.LastStepSearch) switch
        {
            null => "本步暂无检索记录。新步骤或重回原处时优先用 web_search 核实攻略。",
            { Returned: null } => "上次检索未拿到结果。",
            { Returned: 0 } => "上次未返回结果。",
            { TitleOrSnippetMatches: 0 } => "摘要未命中步骤，相关页面可查正文。",
            _ => "",
        });

    /// <summary>只写公开资料的版本指纹，便于核实新一轮实际读取了哪次修改。</summary>
    private static string? Fingerprint(string? reference) => string.IsNullOrEmpty(reference) ? null :
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(reference)))[..12];

    /// <summary>在实时图之前放参照图，单列采集间隔和已完成的模型输入。图像只进入图像字段。</summary>
    internal static void AppendComparison(List<object> content, IAdvisorHistory? history, ExecutionFeedback? execution)
    {
        if (execution?.DeliveryFrame is { } delivery)
        {
            content.Add(new { type = "text", text = $"建议交接时 Lumine 收到的画面，第 {delivery.Id} 帧。随后是复查画面。" });
            content.Add(HistoryTools.Image(delivery.Jpeg));
            return;
        }
        if (history?.Comparison is not { } pair) return;
        var details = JsonSerializer.Serialize(new
        {
            earlierFrame = pair.Earlier.Id, pair.ElapsedSeconds, pair.CompletedBatches, pair.MouseDx, pair.MouseDy,
            pair.WheelUp, pair.WheelDown, pair.Keys,
        }, Json);
        content.Add(new { type = "text", text = "较早画面，随后是当前画面。期间已完成的输入 " + details });
        content.Add(HistoryTools.Image(pair.Earlier.Jpeg));
    }

    /// <summary>按实际交接帧过滤同局输入。包含携带建议的请求，不把此前的按键当作执行结果。</summary>
    internal object? KeysSinceDelivery(IAdvisorHistory? history)
    {
        if (input.LastDelivery is not { FrameId: > 0 } delivery || history is null ||
            delivery.Run != history.Index.Run) return null;
        return history.Index.LastExecutedKeyFrame?.Where(pair => pair.Value >= delivery.FrameId)
            .ToDictionary(pair => pair.Key, pair => new { lastExecutedFrameId = pair.Value });
    }

    /// <summary>只核对本局本步尚待助手判断的建议。实发批次和取图时刻共同约束反馈范围。</summary>
    internal ExecutionFeedback? ExecutionSinceDelivery(IAdvisorHistory? history, int current, double at)
    {
        if (input.LastDelivery is not { Outcome: "pending", FrameId: int first } delivery ||
            history is null || delivery.Run != history.Index.Run || !DeliveredThisStep(delivery) ||
            first < 1 || current <= first) return null;
        return ExecutionFeedback.Collect(history, first, current, at);
    }

    /// <summary>用同一个交接编号关联建议、三次采集和实发动作。刷新只更新复查帧与执行记录。</summary>
    internal object? DeliverySummary(ExecutionFeedback? execution, int current, double at)
    {
        if (execution is null || input.LastDelivery is not { } sent) return NoteSummary(input.LastDelivery, delivery: true);
        return new
        {
            sent.TurnId, sent.Attempt, sent.Expected, sent.Outcome, sent.State, sent.FrameId, sent.At,
            frames = new
            {
                source = new { id = sent.SourceFrameId, at = sent.SourceAt },
                delivery = new { id = sent.FrameId, sent.At, imageAvailable = execution.DeliveryFrame is not null },
                review = new { id = current, at },
            },
            execution,
        };
    }

    /// <summary>只列上次观察以来本步已经执行的键。最后执行帧可能是长按的末帧，是否回查按下前后的画面由助手选择。</summary>
    internal void AppendRecentKeys(List<object> content, IAdvisorHistory? history, int current)
    {
        if (input.PreviousObservation is not { FrameId: > 0 } prior ||
            history?.Index.LastExecutedKeyFrame is not { Count: > 0 } keys || prior.Run != history.Index.Run) return;
        var from = Math.Max(prior.FrameId.Value, input.TaskStart?.FrameId ?? 1);
        var recent = keys.Where(pair => pair.Value >= from && pair.Value < current).ToDictionary();
        if (recent.Count == 0) return;
        content.Add(new
        {
            type = "text",
            text = "上轮至今已执行（按键或滚轮方向→最后帧）" + JsonSerializer.Serialize(recent, Json) +
                (Continuous ? "。可用 read_history(kind=interactions) 核对交互前后。" :
                "。若当前画面提示的键已按过，先用 read_history(kind=interactions,key,count,afterSeconds) 查该键交互前后。已生效就接着做下一步。"),
        });
    }

    /// <summary>显式提供观察起点和跨度，原图是否可查由 trackedTaskFrameId 单独表示。</summary>
    internal object? TaskStart(double at) => input.TaskStart is { } start
        ? new { start.FrameId, goalChangeAtStart = Continuous ? null : start.GoalChangeAtStart,
            evidence = Continuous || CompactNotes ? null : start.Evidence,
            elapsedSeconds = Math.Max(0, at - start.At) } : null;

    /// <summary>仅记录允许落盘的工具参数、来源与状态。</summary>
    internal void Log(string kind, object data) =>
        trace?.Append(input.History?.Index.Run ?? _turn, _turn, _frame, kind, data, settings.ApiKey);

    /// <summary>当前画面对应的只读历史。</summary>
    private HistoryTools? _history = input.History is null ? null : new(input.History);
    /// <summary>更换快照前已经读取的历史页数。</summary>
    private int _priorReads;
    /// <summary>本轮检索返回的来源，模型只按编号选择网页。</summary>
    private readonly List<GuideSource> _sources = [];
    /// <summary>按来源保留模型选择的公开步骤原文，用于标注后续读页结果。</summary>
    private readonly Dictionary<int, string> _stepText = [];
    /// <summary>本轮已交给模型的正文片段，仅用于验证引文，结束即释放。</summary>
    private readonly Dictionary<int, List<string>> _pages = [];
    /// <summary>插图编号只在本轮原始来源下有效，模型不能写入下载地址。</summary>
    private readonly Dictionary<int, GuideFigure[]> _figures = [];
    /// <summary>只沿用已选中的公开图片，禁止在停用搜索后继续传递。</summary>
    private GuideReference? _reference;
    /// <summary>实际发起的搜索及正文请求次数。</summary>
    private int _webCalls;
    /// <summary>资料库文本读取不触发联网后的强制刷新。</summary>
    private int _localCalls;
    /// <summary>图片只在助手明确选择时读取，随后附上最新实况。</summary>
    private int _localPictures;
    /// <summary>仅本地模式读取，在一轮内固定可选编号与正文。</summary>
    private GuideLibrary.Catalog? _catalog;
    /// <summary>应用未配置资料目录时明确报告无库。</summary>
    private GuideLibrary.Catalog Catalog => _catalog ??= library?.Open(input.Game) ?? new("missing", []);
    /// <summary>只在任务步骤和当前库都能确认时沿用模型上轮选取的本地资料。</summary>
    private GuideLibrary.Entry? RecalledEntry()
    {
        if (!IsLibrary || input.LastStepSearch is not { LibraryEntryId: { } id, StepText: { Length: > 0 } step })
            return null;
        var tracked = input.TrackedTask.Trim();
        if (!tracked.Equals(step, StringComparison.OrdinalIgnoreCase) &&
            !tracked[(tracked.LastIndexOfAny([':', '：']) + 1)..].Trim().Equals(step, StringComparison.OrdinalIgnoreCase))
            return null;
        var matches = Catalog.Entries.Where(e => e.Matches(step)).ToArray();
        return matches.Length == 1 && matches[0].Id == id ? matches[0] : null;
    }

    /// <summary>告知本步检索状态，不在未命中时切换来源。</summary>
    private string LibraryReview => Catalog.Status != "ready" ? "本地攻略库不可用。" :
        (_lookup ?? input.LastStepSearch) switch
        {
            null => "本步暂无检索记录，可用 guide_search。",
            { Returned: 0 } => "上次未命中，请核对当前任务步骤。可用 guide_search 列目录。",
            _ => "",
        };
    /// <summary>历史、模型输出和网页在输入中作为普通数据。</summary>
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>模型自行决定是否以及如何检索。未指定数量时使用提供商默认值。</summary>
    private static readonly JsonNode Search = JsonNode.Parse("""
        {"type":"function","function":{"name":"web_search",
        "description":"Search public game guides. Select the result count or omit it for the provider default. Results include source IDs and provider text. Use only public game terms; never include private data, credentials, player identifiers, chat or URLs.",
        "parameters":{"type":"object","properties":{
          "query":{"type":"string"},"count":{"type":"integer","minimum":1},
          "stepText":{"type":"string","description":"Verbatim public step label without distance or game name. Checked locally against titles, snippets and fetched text. No results are filtered."},
          "objective":{"type":"string","description":"Optional search objective."},
          "page":{"type":"integer","minimum":1,"description":"Starting page for custom JSON search only."},
          "depth":{"type":"integer","minimum":1,"maximum":5,"description":"FreeResearch plugin research depth, if a research pass is desired."}
        },"required":["query"],"additionalProperties":false}}}
        """)!;

    /// <summary>只有可用本地检索记录的任务才提供复用参数。自定义服务的参数保持不变。</summary>
    private bool CanReuse => CanSearch && settings.Provider is SearchProvider.Auto or SearchProvider.FreeResearch or SearchProvider.Unified &&
        trace is not null && input.GuideRuns is { Count: > 0 };

    /// <summary>本机查询已安装插件的引擎，不联网，不返回任何密钥或地址。</summary>
    private static readonly JsonNode Engines = JsonNode.Parse("""
        {"type":"function","function":{"name":"list_search_engines",
        "description":"List installed web engines and setup status. Configured does not guarantee remaining quota.",
        "parameters":{"type":"object","properties":{},"additionalProperties":false}}}
        """)!;

    /// <summary>只在副本添加参数，避免多个会话共享可变工具定义。</summary>
    private JsonNode SearchOptions()
    {
        if (settings.Provider == SearchProvider.Custom) return Search;
        var tool = Search.DeepClone();
        if (settings.Provider == SearchProvider.Unified)
        {
            var routes = new List<string> { "auto", "free" };
            if (SupervisorSettings.ValidEndpoint(settings.SearchUrl)) routes.Add("custom");
            if (!string.IsNullOrWhiteSpace(settings.SearchModel)) routes.AddRange(["responses", "chat"]);
            tool["function"]!["parameters"]!["properties"]!["route"] = new JsonObject
            {
                ["type"] = "string", ["enum"] = JsonSerializer.SerializeToNode(routes),
                ["description"] = "Auto uses the visual model's native search then FreeResearch. Free calls FreeResearch directly. When configured, custom uses the JSON search service, responses or chat calls the dedicated search model on this gateway. Chat links require verification.",
            };
        }
        tool["function"]!["parameters"]!["properties"]!["engines"] = JsonNode.Parse("""
            {"type":"array","items":{"type":"string"},"minItems":1,
            "description":"Optional. Search only these configured IDs from list_search_engines, overriding automatic routing and depth."}
            """);
        if (!CanReuse) return tool;
        tool["function"]!["parameters"]!["properties"]!["savedOnly"] = new JsonObject
        {
            ["type"] = "boolean",
            ["description"] = "Search prior public results for this goal without a new web query. FreeResearchCache means saved results, also used if live search fails.",
        };
        return tool;
    }

    /// <summary>只允许读取本轮 FreeResearch 检索到的来源，偏移和长度由模型给出。</summary>
    private static readonly JsonNode Fetch = JsonNode.Parse("""
        {"type":"function","function":{"name":"web_fetch",
        "description":"Read text and list images from a fetchable result this turn. Use offset to continue, or request a listed imageId to compare a guide map or illustration with the game.",
        "parameters":{"type":"object","properties":{
          "sourceId":{"type":"integer","minimum":1},"offset":{"type":"integer","minimum":0},
          "maxCharacters":{"type":"integer","minimum":1},"imageId":{"type":"integer","minimum":1},
          "remember":{"type":"boolean","description":"Keep the selected image for future observations, replacing the previous reference. Default true. False views it once."}
        },"required":["sourceId"],"additionalProperties":false}}}
        """)!;

    /// <summary>助手可显式释放已保留的参考图。</summary>
    private static readonly JsonNode ForgetImage = JsonNode.Parse("""
        {"type":"function","function":{"name":"forget_guide_image",
        "description":"Clear the saved guide image when it is no longer relevant.",
        "parameters":{"type":"object","properties":{},"additionalProperties":false}}}
        """)!;

    /// <summary>获取新画面时也更新可访问的历史范围和场景校验依据。</summary>
    private static readonly JsonNode Refresh = JsonNode.Parse("""
        {"type":"function","function":{"name":"current_frame",
        "description":"Get a fresh game screenshot and updated history index without ending this turn.",
        "parameters":{"type":"object","properties":{},"additionalProperties":false}}}
        """)!;

    /// <summary>输入暂停和手动按键分别授权，只有支持暂停并刷新现场的实时会话可申请。</summary>
    private bool CanHold => settings.Enabled && settings.AllowTimedWait && input.CanAppend &&
        input.Refresh is not null && input.RefreshWithHold is not null;

    /// <summary>巡查只能申请在下一次独立诊断前停下，不能直接占用输入。</summary>
    private bool CanInspect => input.Phase != AdvisorPhase.Watch && CanHold;

    /// <summary>允许助手在瞬时界面上暂时释放输入。不改变普通刷新或检索时的自动刷新。</summary>
    private JsonNode RefreshOptions()
    {
        if (!CanInspect) return Refresh;
        var tool = Refresh.DeepClone();
        tool["function"]!["parameters"]!["properties"]!["holdSeconds"] = JsonNode.Parse("""
            {"type":"number","minimum":0,"description":"Optional. If the scene changes before advice arrives, pause inputs now and inspect a fresh frame. Gameplay continues. Budget for your response using previousReviewSeconds. During game_step control, a positive value extends the deadline. Zero only releases an ordinary inspection."}
            """);
        return tool;
    }

    /// <summary>只在用户显式允许时公开。与安排下次观察的时间分开。</summary>
    private static readonly JsonNode TimedWait = JsonNode.Parse("""
        {"type":"function","function":{"name":"wait_in_game",
        "description":"Call alone to keep the game idle for a chosen duration while observations continue. Check waitRemainingSeconds. Zero or a new hint resumes play. Use only when standing still helps. nextObservationSeconds alone never stops movement.",
        "parameters":{"type":"object","properties":{
          "seconds":{"type":"number","minimum":0},"reason":{"type":"string","minLength":1},
          "nextObservationSeconds":{"type":"number","minimum":0}
        },"required":["seconds","reason"],"additionalProperties":false}}}
        """)!;

    /// <summary>显式提交模型自己编写的游戏内消息，结束本轮观察。</summary>
    private static readonly JsonNode Send = JsonNode.Parse("""
        {"type":"function","function":{"name":"send_to_lumine",
        "description":"Correct stalled or off-course play with a new in-game instruction. Call alone. By default this interrupts the current plan. Use record_observation for normal progress.",
        "parameters":{"type":"object","properties":{
          "message":{"type":"string","minLength":1,"description":"One short, positive instruction for the next action and its visible target. Keep later steps in plan and the success signal in expected."},"replan":{"type":"boolean","description":"Request immediate replanning if supported. Default true."},
          "expected":{"type":"string"},"state":{"type":"string"},"objective":{"type":"string"},
          "stepMemory":{"type":"string","description":"Replace your brief record of completed items, verified landmarks and failed attempts for this step. Omit to keep, empty to clear. Only message goes to Lumine."},
          "sessionMemory":{"type":"string","description":"Replace your brief notes on verified landmarks and results useful across steps this run. Omit to keep, empty to clear."},
          "goalChange":{"type":"string","description":"Visible change toward the goal for progress or completion."},
          "taskUpdate":{"type":"object","description":"Actual tracker changes only. A highlighted item or an offer to start tracking is not confirmation. Independent of activeTask.",
            "properties":{"stepText":{"type":"string","description":"Copy the tracked step verbatim. Exclude the user goal, notifications, distance and changing counts. Empty to clear a finished step."},
            "prerequisite":{"type":"string","description":"Separate blocking requirement and its current step. Empty when resolved."},
            "reason":{"type":"string","description":"Visible evidence linking the change to the user's goal."}},
            "required":["stepText","reason"],"additionalProperties":false},
          "sourceIds":{"type":"array","items":{"type":"integer","minimum":1},"description":"Only sources used in this recommendation."},
          "sourceEvidence":{"type":"array","description":"Brief exact supporting text from each used source.",
            "items":{"type":"object","properties":{"sourceId":{"type":"integer","minimum":1},"quote":{"type":"string"}},
            "required":["sourceId","quote"],"additionalProperties":false}},
          "evidence":{"type":"string"},"plan":{"type":"string"},"outcome":{"type":"string"},
          "nextRead":{"type":"array","description":"Prefetch these read_history requests at the next observation. Each item uses the same parameters as read_history.","items":{"type":"object"}},"nextObservationSeconds":{"type":"number","minimum":0}
        },"required":["message"],"additionalProperties":false}}}
        """)!;

    /// <summary>先展示不影响游戏操作的结束方式，工具选择仍由模型决定。</summary>
    private static readonly JsonNode Observe = ObservationSchema();

    /// <summary>沿用同一套观察字段，去掉建议文本、执行结果预期和重新规划参数。</summary>
    private static JsonNode ObservationSchema()
    {
        var tool = Send.DeepClone();
        var function = tool["function"]!;
        function["name"] = "record_observation";
        function["description"] = "Record evidence and finish without interrupting play. Call alone when play is on track, including when the last action is already working.";
        var parameters = function["parameters"]!.AsObject();
        parameters.Remove("required");
        var fields = parameters["properties"]!.AsObject();
        fields.Remove("message");
        fields.Remove("replan");
        fields.Remove("expected");
        return tool;
    }

    /// <summary>仅按已选游戏检索，空查询可以发现条目编号。</summary>
    private static readonly JsonNode LocalSearch = JsonNode.Parse("""
        {"type":"function","function":{"name":"guide_search",
        "description":"Search local guides for this game by current step or keywords. Empty arguments list the catalog. Omit count for all matches. Check exactStep against the current task.",
        "parameters":{"type":"object","properties":{
          "query":{"type":"string"},"stepText":{"type":"string","description":"Verbatim current task step without distance, notification or goal. similarStep is a possible misreading only."},
          "count":{"type":"integer","minimum":1},
          "catalogOnMiss":{"type":"boolean","description":"Include a separate list of entry ids and titles on no match. Default true."},
          "remember":{"type":"boolean","description":"Reuse a unique exact match while tracking this step. Default true. Set false for a one-time lookup."}
        },"additionalProperties":false}}}
        """)!;

    /// <summary>只接受资料库中的固定条目及配图编号。</summary>
    private static readonly JsonNode LocalRead = JsonNode.Parse("""
        {"type":"function","function":{"name":"guide_read",
        "description":"Read a local entry by stable id. Add a listed imageId to compare that illustration to gameplay.",
        "parameters":{"type":"object","properties":{"id":{"type":"string"},"imageId":{"type":"integer","minimum":1}},"required":["id"],"additionalProperties":false}}}
        """)!;

    /// <summary>本地检索无需配置网络搜索客户端。</summary>
    internal bool IsLibrary => settings.Enabled && settings.SearchEnabled && settings.Provider == SearchProvider.Library;
    /// <summary>提示、服务信息和工具声明共用同一可用条件。</summary>
    public bool CanSearch => IsLibrary || settings.Enabled && settings.SearchEnabled && input.Search is not null;

    /// <summary>选项关闭时不提供联网工具，调用分发也复用此白名单。</summary>
    public IEnumerable<JsonNode> Schemas()
    {
        if (_history is not null) yield return HistoryTools.Schema;
        if (archive is not null && _history is not null && input.GuideRuns is { Count: > 0 }) yield return ArchiveSchema;
        if (Continuous) yield return ReadContext;
        if (Continuous && (input.Board is { Length: > 0 } || input.BoardHistory is { Count: > 0 } || CanStep))
            yield return ReadBoardSchema;
        if (input.Refresh is not null) yield return RefreshOptions();
        if (Observing)
        {
            yield return CycleObservation();
            yield break;
        }
        if (CanStep)
        {
            var burst = BurstSchema.DeepClone();
            AddSceneFields(burst);
            yield return burst;
            yield return StepSchema;
        }
        if (AvailableSkills.Length > 0) yield return SkillSchema;
        if (input.WorkingNotes is not null) yield return NoteOptions();
        if (ExperienceCount is not null)
            foreach (var tool in MemorySchemas) yield return tool;
        if (IsLibrary)
        {
            yield return LocalSearch;
            yield return LocalRead;
        }
        else if (IsCommunity && CanSearch)
        {
            yield return SiteSearch;
            yield return SiteRead;
        }
        if (CanSearch && !IsLibrary && settings.Provider != SearchProvider.Community)
        {
            yield return SearchOptions();
            if (settings.Provider != SearchProvider.Custom)
            {
                yield return Engines;
                yield return Fetch;
                yield return ForgetImage;
            }
        }
        if (settings.Enabled && settings.AllowTimedWait && input.CanAppend)
        {
            yield return WithPendingGoal(WithInputReview(Observe));
            yield return TimedWait;
            var send = WithInputReview(Send);
            send["function"]!["parameters"]!["properties"]!["reviewHoldSeconds"] = JsonNode.Parse("""
                {"type":"number","minimum":0,"description":"Optional. To inspect a transient screen, allow nextObservationSeconds for it to appear, then hold input for up to reviewHoldSeconds. Budget more than previousReviewSeconds for your reply. Play resumes on reply, error or expiry. Requires both values."}
                """);
            yield return AdviceSchema(send);
        }
        else
        {
            yield return WithPendingGoal(Observe);
            if (!Continuous || input.CanAppend) yield return AdviceSchema(Send);
        }
    }

    /// <summary>按需复查模型已经执行的输入，不接收指令序列或本机按键。</summary>
    private static JsonNode WithInputReview(JsonNode source)
    {
        var tool = source.DeepClone();
        tool["function"]!["parameters"]!["properties"]!["reviewOnInput"] = JsonNode.Parse("""
            {"type":"object","description":"Until nextObservationSeconds, wake once if Lumine executes key, then pause input for up to holdSeconds. Zero only wakes. On record_observation, a key already executed since the image only wakes you with inputReview.duringReviewActionId. No pause on timeout. Omit reviewHoldSeconds.",
             "properties":{"key":{"type":"string","description":"One keyboard or mouse button name from action history."},"holdSeconds":{"type":"number","minimum":0}},
             "required":["key","holdSeconds"],"additionalProperties":false}
            """);
        return tool;
    }

    /// <summary>记录调阅范围和匹配条件类型，不在即时调用或预读日志中复制检索片段。</summary>
    private static object? TraceRead(HistoryRead? r) => r is null ? null : new
    {
        r.Kind, r.Count, r.Before, r.Ids, r.Key, r.AfterSeconds, hasFind = !string.IsNullOrWhiteSpace(r.Find), r.Outcome,
    };

    /// <summary>可选的公开配图先于实时画面放置，旧来源编号不跨轮。</summary>
    public void Prefetch(List<object> content, ExecutionFeedback? execution = null, HistoryFrame? previous = null)
    {
        var entry = RecalledEntry();
        if (!Continuous && entry is not null)
        {
            var recalled = LibraryResult(entry, input.LastStepSearch!.StepText, false);
            content.Add(new { type = "text", text = "本步已查的本地攻略 " + JsonSerializer.Serialize(recalled, Json) });
        }
        if (!Continuous) AppendNotes(content);
        if (CanSearch && !IsLibrary && settings.Provider is not (SearchProvider.Community or SearchProvider.Custom) && input.GuideReference is { } saved)
        {
            _reference = saved;
            if (!Continuous)
            {
                content.Add(new { type = "text", text = $"Saved web reference (not live): {saved.Title} / {saved.Caption}" });
                content.Add(PublicImage(saved.Image));
            }
        }
        Log("start", new { phase = input.Phase.ToString(), input.TrackedTask, input.Prerequisite,
            activeTask = input.ActiveTask?.Name, focusFrame = input.ActiveTask?.FrameId,
            pendingGoalFrame = input.PendingGoal?.SourceFrameId, prefetch = input.Prefetch?.Select(TraceRead), provider = CanSearch ? settings.Provider.ToString() : null,
            historyFrames = input.History?.Index.Frames.Count,
            decisions = input.NewDecisions?.Select(d => d.Id), lastDelivery = input.LastDelivery?.TurnId,
            handoff = input.LastHandoff?.Status, handoffFrame = input.LastHandoff?.CheckedFrameId,
            deliveryFrame = input.LastDelivery?.FrameId, input.TrackedTaskFrameId, lastFailed = input.LastFailedAttempt?.TurnId,
            executionBatches = execution?.CompletedBatches, executionSegments = execution?.Segments.Count,
            hasSessionReference = !string.IsNullOrEmpty(input.SessionReference), taskStartFrame = input.TaskStart?.FrameId,
            earlierFrame = input.ClosestEarlierView?.FrameId, referenceRevision = Fingerprint(input.SessionReference),
            comparisonFrame = execution?.DeliveryFrame?.Id ?? previous?.Id ?? input.History?.Comparison?.Earlier.Id,
            comparisonSeconds = (execution?.DeliveryFrame ?? previous) is { } start ? input.At - start.At : input.History?.Comparison?.ElapsedSeconds,
            lastStepSearch = CanSearch ? input.LastStepSearch : null, libraryStatus = IsLibrary ? Catalog.Status : null,
            skillNames = AvailableSkills.Length > 0 ? AvailableSkills.Select(s => s.Name) : null,
            recalledEntry = entry?.Id, unsentPlan = UnsentPlan, input.WaitRemainingSeconds,
            hasStepMemory = input.StepMemory is not null, hasSessionMemory = input.SessionMemory is not null,
            boardCount = input.Board?.Length, canStep = CanStep, input.Resuming, input.DiagnosisPaused, controlStartFrame = input.Control?.StartFrame, controlExpired = input.Control?.Expired,
            experienceCount = ExperienceCount,
            input.StepDeliveries, input.InputReview, stepPassages = StepPassages?.Length ?? 0,
            hasUnverifiedStep = IsCommunity && CanSearch && input.UnverifiedStep is not null &&
                string.IsNullOrWhiteSpace(input.TrackedTask) && input.LastStepSearch is null,
            previousState = input.PreviousObservation?.State, guideImage = _reference is not null,
            noteKinds = input.WorkingNotes?.GroupBy(n => n.Kind).ToDictionary(g => g.Key, g => g.Count()) });
        if (input.Phase != AdvisorPhase.Diagnose) _history?.Prefetch(input.Prefetch ?? [], content);
    }

    /// <summary>当前工具与检索使用相同的步骤原文字段，仍接受旧模型报告中的 task。</summary>
    private sealed record StepReport(string? StepText, string? Reason, string? Prerequisite, string? Task);

    /// <summary>允许模型自行决定下一次唤醒时间和预读。</summary>
    private sealed record Report(string? Message, string? State, string? Objective, string? Evidence,
        string? Plan, string? Expected, string? Outcome, bool? Replan, HistoryRead[]? NextRead,
        double? NextObservationSeconds, StepReport? TaskUpdate, int[]? SourceIds, Excerpt[]? SourceEvidence,
        string? GoalChange, double? ReviewHoldSeconds, string? StepMemory, string? SessionMemory);

    /// <summary>模型给出的单个来源编号和原文，必须与本轮已返回的数据核对。</summary>
    private sealed record Excerpt(int SourceId, string? Quote);

    /// <summary>未提供引文时保持未知。工作流不得把匹配当成任务完成或建议正确的凭据。</summary>
    private GuideCitation Check(int id, Excerpt[]? excerpts)
    {
        var source = _sources[id - 1];
        var quote = excerpts?.FirstOrDefault(e => e?.SourceId == id)?.Quote?.Trim();
        if (string.IsNullOrEmpty(quote)) return new(source.Title, source.Url, null, null);
        var found = source.Title.Contains(quote, StringComparison.Ordinal) ||
            source.Snippet.Contains(quote, StringComparison.Ordinal) ||
            (_pages.TryGetValue(id, out var pages) && pages.Any(p => p.Contains(quote, StringComparison.Ordinal)));
        return new(source.Title, source.Url, found && !IsCommunity ? quote : null, found);
    }

    /// <summary>只有 send_to_lumine 产生可交接消息，普通 JSON 中出现 message 或 hint 也不会发送。</summary>
    public Assessment Finish(JsonObject data, bool send = false, bool observe = false)
    {
        var value = data.Deserialize<Report>(Json) ?? throw new JsonException("Missing report");
        if (send && Continuous && (input.Phase != AdvisorPhase.Diagnose || !input.CanAppend ||
            string.IsNullOrWhiteSpace(value.Evidence) || string.IsNullOrWhiteSpace(value.Expected)))
            throw new ArgumentException("Only a diagnosis with evidence and an expected result may send advice.");
        // 只有真实工具调用能主动交还，普通 JSON、记录和错误均保留当前控制权。
        var release = CanStep && _control is not null && (send || observe) &&
            !string.IsNullOrWhiteSpace(value.Evidence) ? data["releaseControl"]?.GetValue<string>()?.Trim() : null;
        var text = send ? value.Message?.Trim() ?? "" : "";
        if (send && (text.Length == 0 || text.Contains("<|") || text.Contains("|>") ||
            text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))))
            throw new ArgumentException("Invalid in-game message");
        var state = value.State is "blocked" or "complete" or "progress" or "waiting" ? value.State : "unknown";
        var goalChange = string.IsNullOrWhiteSpace(value.GoalChange) ? null : value.GoalChange.Trim();
        if (state is "progress" or "complete" && goalChange is null) state = "unknown";
        var outcome = (!Continuous || input.Phase == AdvisorPhase.Verify) && PendingDelivery && !string.IsNullOrWhiteSpace(value.Evidence) &&
            value.Outcome is "success" or "failed" ? value.Outcome : "unknown";
        var continueHelp = observe && !send && CanContinue && outcome == "success" && state != "complete" &&
            data["continueHelp"] is JsonValue requested && requested.TryGetValue<bool>(out var follow) && follow;
        var diagnose = continueHelp || Observing && state == "blocked" && !string.IsNullOrWhiteSpace(value.Evidence) &&
            (input.Phase == AdvisorPhase.Watch || outcome == "failed");
        var pauseForDiagnosis = diagnose && observe && !send && CanHold &&
            data["pauseForDiagnosis"] is JsonValue pause && pause.TryGetValue<bool>(out var hold) && hold;
        var after = value.NextObservationSeconds ?? (input.Phase == AdvisorPhase.Watch && !diagnose ? WatchSeconds : (double?)null);
        InputReviewRequest? reviewOnInput = null;
        if (!Observing && (send || observe) && input.CanAppend && settings.Enabled && settings.AllowTimedWait &&
            data["reviewOnInput"] is { } request)
        {
            if (request is not JsonObject watch || watch["key"]?.GetValue<string>()?.Trim() is not { Length: > 0 } name ||
                !KeyNames.TryCanonical(name, out var key) ||
                watch["holdSeconds"]?.GetValue<double>() is not (>= 0 and < double.PositiveInfinity) ||
                value.NextObservationSeconds is { } interval && !(interval >= 0 && interval < TimeSpan.MaxValue.TotalSeconds) ||
                value.ReviewHoldSeconds is not null)
                throw new ArgumentException("Invalid input review");
            reviewOnInput = new(key, watch["holdSeconds"]!.GetValue<double>());
        }
        var reviewHoldSeconds = send && input.CanAppend && settings.Enabled && settings.AllowTimedWait &&
            value.NextObservationSeconds is >= 0 and < double.PositiveInfinity &&
            value.ReviewHoldSeconds is > 0 and < double.PositiveInfinity ? value.ReviewHoldSeconds : null;
        var update = value.TaskUpdate is { } change && (change.StepText ?? change.Task) is { } step &&
            !string.IsNullOrWhiteSpace(change.Reason) ? new TaskUpdate(step, change.Reason, change.Prerequisite) : null;
        var adopted = value.SourceIds?.Where(id => id > 0 && id <= _sources.Count).Distinct().ToArray();
        var citations = adopted?.Select(id => Check(id, value.SourceEvidence)).ToArray();
        var goalUpdate = send ? ReadGoalUpdate(data, value.Evidence) : observe ? ReadObservedGoal(data, value.Evidence) : null;
        var focusUpdate = observe && !send ? ReadFocusUpdate(data, update) : null;
        if (Continuous && (observe || send)) UpdateBoard(data);
        Log(send ? "submitted" : "observed", new { state, outcome, value.Objective, message = text,
            taskUpdate = update, sourceIds = adopted, citations, value.Expected, nextObservationSeconds = after,
            phase = input.Phase.ToString(), requestDiagnosis = diagnose, continueHelp, pauseForDiagnosis,
            goalChange, goalUpdate, focusUpdate, reviewHoldSeconds, reviewOnInput, releaseControl = release, controlStartFrame = _control?.Frame });
        return new(state, value.Objective ?? "", value.Evidence ?? "", value.Plan ?? "", text,
            value.Expected ?? "", outcome, value.NextRead, _priorReads + (_history?.Reads ?? 0),
            send && (value.Replan ?? true), _sources.ToArray(), _webCalls + _localCalls, after,
            update, _turn, citations, GuideReference: _reference, GoalChange: goalChange, ReviewHoldSeconds: reviewHoldSeconds,
            Lookup: _lookup ?? _viewedPassages, StepMemory: value.StepMemory, SessionMemory: value.SessionMemory,
            ReviewOnInput: reviewOnInput, RequestDiagnosis: diagnose, GoalUpdate: goalUpdate, FocusUpdate: focusUpdate,
            Board: _boardChanges, PauseForDiagnosis: pauseForDiagnosis,
            BoardEdits: _boardEdits.Count > 0 ? _boardEdits.ToArray() : null, ReleaseControl: release);
    }

    /// <summary>仅独立调用才能请求等待，普通答复中的同名字段无效。</summary>
    private Assessment RequestWait(JsonObject args)
    {
        var seconds = args["seconds"]?.GetValue<double>() ?? -1;
        var reason = args["reason"]?.GetValue<string>()?.Trim();
        var next = args["nextObservationSeconds"]?.GetValue<double>();
        if (!double.IsFinite(seconds) || seconds < 0 || string.IsNullOrWhiteSpace(reason) ||
            next is < 0 || (next.HasValue && !double.IsFinite(next.Value))) throw new ArgumentException("Invalid wait");
        Log("wait_requested", new { seconds, nextObservationSeconds = next });
        return new("waiting", input.TrackedTask, "", reason, "", "", "unknown",
            ReadCount: _priorReads + (_history?.Reads ?? 0), Replan: false, Sources: _sources.ToArray(),
            SearchCount: _webCalls + _localCalls, NextObservationSeconds: next, TurnId: _turn, WaitSeconds: seconds, GuideReference: _reference,
            Lookup: _lookup ?? _viewedPassages);
    }

    /// <summary>只从已发布的定义取字段名和类型。忽略数组下标、未声明的键和异常中的原始值。</summary>
    private static (string? Field, string? Expected) ReportField(JsonNode schema, string? path)
    {
        if (path is null || !path.StartsWith("$.", StringComparison.Ordinal)) return default;
        var names = new List<string>();
        foreach (var part in path[2..].Split('.'))
        {
            var index = part.IndexOf('[');
            var key = index < 0 ? part : part[..index];
            if (schema["properties"]?[key] is not { } field) break;
            var item = index >= 0 ? field["items"] : null;
            names.Add(item is null ? key : key + "[]");
            schema = item ?? field;
        }
        return names.Count == 0 ? default : (string.Join(".", names), schema["type"]?.GetValue<string>());
    }

    /// <summary>保留每个工具消息的 ID，供同一模型继续调阅、查询或选择是否提交建议。</summary>
    public async Task<Assessment?> RespondAsync(JsonArray calls, List<object> messages, CancellationToken token)
    {
        var allowed = Schemas().Select(tool => tool["function"]!).ToDictionary(f => f["name"]!.GetValue<string>());
        var requests = calls.Select(call =>
        {
            var id = call?["id"]?.GetValue<string>();
            var name = call?["function"]?["name"]?.GetValue<string>();
            var arguments = call?["function"]?["arguments"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id) || name is null || !allowed.ContainsKey(name) || arguments is null)
                throw new JsonException("Unknown tool");
            return new { id, type = "function", function = new { name, arguments } };
        }).ToArray();
        messages.Add(new { role = "assistant", content = "", tool_calls = requests });
        var images = new List<object>();
        var reviewedCalls = _webCalls + _localPictures;
        var reviewedContent = 0;
        foreach (var call in requests)
        {
            token.ThrowIfCancellationRequested();
            string content;
            try
            {
                var args = JsonNode.Parse(call.function.arguments) as JsonObject ?? throw new JsonException();
                if (call.function.name is "game_step" or "game_burst")
                {
                    if (requests.Length != 1) content = "No action. Call one input tool alone, then inspect the returned view.";
                    else
                    {
                        content = await StepAsync(args, images, call.function.name == "game_burst", token).ConfigureAwait(false);
                        reviewedContent = images.Count;
                    }
                }
                else if (call.function.name == "wait_in_game")
                {
                    if (_control is not null)
                        content = "Lumine is paused. Use record_observation with nextObservationSeconds to wait under control.";
                    else if (requests.Length == 1) return RequestWait(args);
                    else content = "Not scheduled. Review the results and call wait_in_game separately if needed.";
                }
                else if (call.function.name == "record_observation")
                {
                    if (requests.Length == 1) return Finish(args, observe: true);
                    content = "Not recorded. Review the results and call record_observation separately if desired.";
                }
                else if (call.function.name == "send_to_lumine")
                {
                    if (_control is not null && string.IsNullOrWhiteSpace(args["releaseControl"]?.GetValue<string>()))
                        content = "Nothing sent. Still in control. To hand back, include releaseControl with the visible reason; otherwise keep acting.";
                    else if (Continuous && (string.IsNullOrWhiteSpace(args["evidence"]?.GetValue<string>()) ||
                        string.IsNullOrWhiteSpace(args["expected"]?.GetValue<string>())))
                        content = "Nothing sent. Include current evidence and an observable expected result or use record_observation.";
                    else if (requests.Length == 1) return Finish(args, true);
                    else content = "Not sent. Review the tool results and call send_to_lumine separately if desired.";
                }
                else
                {
                    content = await InvokeAsync(call.function.name, args, images, token).ConfigureAwait(false);
                    if (call.function.name == "current_frame")
                    {
                        reviewedCalls = _webCalls + _localPictures;
                        reviewedContent = images.Count;
                    }
                }
            }
            catch (PlaceholderPageException) when (!token.IsCancellationRequested)
            {
                Log("page_unavailable", new { call = _webCalls, reason = "placeholder" });
                content = "Only a loading placeholder was returned. No article text was read. Another source may have the full guide.";
            }
            catch (JsonException ex) when (!token.IsCancellationRequested &&
                call.function.name is "record_observation" or "send_to_lumine")
            {
                var (field, expected) = ReportField(allowed[call.function.name]["parameters"]!, ex.Path);
                Log("tool_error", new { tool = call.function.name, error = nameof(JsonException), field, expected,
                    stage = ex.Path is null ? "parse" : "report" });
                var problem = field is not null && expected is not null
                    ? $"Expected {field} to be of type {expected}."
                    : "Use a valid JSON object matching the tool schema.";
                content = $"{problem} Nothing recorded or sent. Correct the arguments and retry.";
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is JsonException or
                ArgumentException or InvalidOperationException or HttpRequestException or NotSupportedException or TaskCanceledException)
            {
                Log("tool_error", new { tool = call.function.name, error = ex.GetType().Name, status = (ex as HttpRequestException)?.StatusCode });
                content = "Tool failed. Check the arguments or provider availability. No message was sent.";
            }
            token.ThrowIfCancellationRequested();
            messages.Add(new { role = "tool", tool_call_id = call.id, content });
        }

        // 回查历史图和站内读图一样会耗时。同批资料合并刷新，末尾已有实时图时不再请求。
        var heldSample = _sampleHold.Seconds > 0 && images.OfType<GameFrameImage>().Any(i => i.Keyframe.HasValue) &&
            System.Diagnostics.Stopwatch.GetElapsedTime(_sampleHold.Started).TotalSeconds < _sampleHold.Seconds &&
            archive is SshFrameArchive ssh && ssh.RelayFor(settings) is not null;
        if (!heldSample && input.Refresh is not null && (reviewedCalls != _webCalls + _localPictures || reviewedContent != images.Count))
            await RefreshAsync(images, token).ConfigureAwait(false);
        if (images.OfType<GameFrameImage>().LastOrDefault(image => image.Current) is { } latest)
            _heldReference = latest.Intervention ? null : latest.Keyframe?.Frame;
        if (images.Count > 0) messages.Add(new { role = "user", content = images });
        return null;
    }

    /// <summary>暂停也会提交松键的空批次，逐切片核对实发输入，避免正反位移相抵。</summary>
    private int? HeldComparison(AdvisorView view, ExecutionFeedback? execution)
    {
        if (_stepImages is not null || execution?.DeliveryFrame is not null || _heldReference is not int prior ||
            prior >= view.FrameId || archive is not SshFrameArchive ssh || ssh.RelayFor(settings) is null ||
            view.History.Comparison is not { MouseDx: 0, MouseDy: 0, WheelUp: 0, WheelDown: 0, Keys.Length: 0 } pair ||
            pair.Earlier.Id < prior) return null;
        if ((view.History.Index.Actions.Last ?? 0) < prior) return pair.CompletedBatches == 0 ? prior : null;
        var actions = view.History.Read(new("actions", view.FrameId - prior, Before: view.FrameId)).Actions;
        if (actions is not { Length: > 0 }) return null;
        foreach (var batch in actions)
        {
            if (batch.Id < prior || batch.Id >= view.FrameId) continue;
            if (batch.ExtendedKeys is { Length: > 0 } || batch.RetainedKeys is { Length: > 0 } ||
                batch.Slices.Any(slice => slice.HasMouse || slice.Keys.Count > 0)) return null;
        }
        return prior;
    }

    /// <summary>搜索、读页和回看历史期间游戏持续进行。用新帧和期间的决策重新核对进度。</summary>
    private async Task<string> RefreshAsync(List<object> images, CancellationToken token, double? holdSeconds = null)
    {
        if (holdSeconds is { } seconds && (!CanInspect || !double.IsFinite(seconds) || seconds < 0))
            throw new ArgumentException("Inspection hold is unavailable or invalid.");
        var view = holdSeconds is { } duration
            ? await input.RefreshWithHold!(duration, token).ConfigureAwait(false)
            : await input.Refresh!(token).ConfigureAwait(false);
        var count = view.History.Index.Decisions.Count - _seen;
        var delta = count > 0 ? view.History.Read(new("decisions", count)).Decisions : [];
        _frame = view.FrameId;
        _priorReads += _history?.Reads ?? 0;
        _history = new(view.History);
        // 自动刷新没有单独的工具回包。把实时计时放在新图旁，避免沿用轮首的剩余时间。
        double? waitRemainingSeconds = CanInspect ? view.WaitRemainingSeconds : null;
        double? reviewElapsedSeconds = CanInspect ? view.ReviewElapsedSeconds : null;
        var execution = ExecutionSinceDelivery(view.History, view.FrameId, view.At);
        _sampleHold = (System.Diagnostics.Stopwatch.GetTimestamp(), Math.Max(view.WaitRemainingSeconds, view.HoldRemainingSeconds ?? 0));
        var held = _sampleHold.Seconds > 0;
        // 连续暂停中，一秒前的自动采样通常没有推理请求。引用上下文里确实看过的上一张图。
        var heldReference = held ? HeldComparison(view, execution) : null;
        Log("current_frame", new { view.At, holdSeconds, view.HoldRemainingSeconds, waitRemainingSeconds, reviewElapsedSeconds,
            executionBatches = execution?.CompletedBatches, executionSegments = execution?.Segments.Count,
            decisions = delta?.Select(d => d.Id), earlierFrame = view.ClosestEarlierView?.FrameId,
            comparisonFrame = heldReference ?? execution?.DeliveryFrame?.Id ?? view.History.Comparison?.Earlier.Id,
            comparisonSeconds = heldReference.HasValue ? null : execution?.DeliveryFrame is { } start
                ? view.At - start.At : view.History.Comparison?.ElapsedSeconds, heldReference });
        var context = JsonSerializer.Serialize(new { view.FrameId, view.At, waitRemainingSeconds, reviewElapsedSeconds,
            history = view.History.Index, input.LastHandoff, input.ActiveTask, input.PendingGoal,
            inputs = input.PendingGoal is null ? null : InputOverview.Collect(input with
                { History = view.History, FrameId = view.FrameId, At = view.At }),
            lastDelivery = execution is null ? null : DeliverySummary(execution, view.FrameId, view.At),
            keysSinceDelivery = execution is null ? KeysSinceDelivery(view.History) : null, taskStart = TaskStart(view.At),
            closestEarlierView = Continuous ? Location(view.ClosestEarlierView) : EarlierSummary(view.ClosestEarlierView),
            newDecisions = Continuous ? null : (delta ?? []).Concat(input.NewDecisions ?? []) }, Json);
        // 逐步操作已保留两张实拍。暂停中的自动对照帧没有进入游戏模型归档。
        if (heldReference is int reference)
            images.Add(new { type = "text", text = $"对照本轮已附的暂停画面 frameId={reference}。" });
        else if (_stepImages is null || view.HoldRemainingSeconds is not > 0 || execution?.DeliveryFrame is not null)
            AppendComparison(images, view.History, execution);
        var timing = CanInspect && (input.WaitRemainingSeconds > 0 || view.HoldRemainingSeconds is not null)
            ? "waitRemainingSeconds 是此刻剩余的输入暂停时间，查资料也计时。需要时可用 current_frame(holdSeconds) 重新取图。\n" : "";
        images.Add(new { type = "text", text = $"Current frame ID {view.FrameId}: " + context + "\n" + timing + (Continuous ? "" : Review) });
        images.Add(new GameFrameImage(view.Jpeg, current: true, waiting: held,
            run: view.History.Index.Run, frameId: view.FrameId));
        if (execution is null) AppendRecentKeys(images, view.History, view.FrameId);
        return JsonSerializer.Serialize(new { view.FrameId, view.At, view.HoldRemainingSeconds, waitRemainingSeconds,
            reviewElapsedSeconds, history = view.History.Index }, Json);
    }

    /// <summary>正常检索保持服务优先级。复用仅返回同一任务的公开结果，取消时不进入回退。</summary>
    private async Task<GuideSource[]> SearchAsync(GuideRequest request, string? step, bool savedOnly, CancellationToken token)
    {
        if (!CanReuse || request.Engines is not null || request.Route is not (null or "auto" or "free"))
        {
            if (savedOnly) throw new ArgumentException("No saved search available.");
            return await input.Search!.FindAsync(settings, request, token).ConfigureAwait(false);
        }
        if (savedOnly) return trace!.FindSaved(input.GuideRuns!, request, step, token);
        try
        {
            var hits = await input.Search!.FindAsync(settings, request, token).ConfigureAwait(false);
            if (hits.Length > 0) return hits;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or
            TaskCanceledException or InvalidOperationException or NotSupportedException or JsonException)
        {
            var saved = trace!.FindSaved(input.GuideRuns!, request, step, token);
            if (saved.Length == 0) throw;
            Log("search_fallback", new { call = _webCalls, error = ex.GetType().Name, status = (ex as HttpRequestException)?.StatusCode });
            return saved;
        }
        return trace!.FindSaved(input.GuideRuns!, request, step, token);
    }

    /// <summary>查询和跨轮复用统一分配本轮来源编号，近似候选单列。</summary>
    private object LibraryResult(GuideLibrary.Entry e, string? step, bool index)
    {
        if (!index) _sources.Add(new(e.Title, e.Source, e.Text, "Library"));
        return new
        {
            e.Id, e.Title, exactStep = e.Matches(step), similarStep = e.Similar(step),
            sourceId = index ? (int?)null : _sources.Count,
            source = index ? null : e.Source, text = index ? null : e.Text,
            images = index ? null : e.Images?.Select((figure, i) => new { imageId = i + 1, figure.Caption }),
        };
    }

    /// <summary>返回可核验的本机条目。目录只列标题，图片内容不写入跟踪日志。</summary>
    private string ReadLibrary(string name, JsonObject args, List<object> images)
    {
        var search = name == "guide_search";
        var id = search ? null : args["id"]?.GetValue<string>() ?? throw new ArgumentException("Missing id");
        var query = args["query"]?.GetValue<string>().Trim() ?? "";
        var step = args["stepText"]?.GetValue<string>().Trim();
        var imageId = search ? null : args["imageId"]?.GetValue<int>();
        var index = search && query.Length == 0 && string.IsNullOrEmpty(step);
        var count = args["count"]?.GetValue<int>();
        var entries = search ? Catalog.Find(query, step, count) :
            Catalog.Entries.Where(e => e.Id == id).ToArray();
        if (imageId is { } number && entries.Length == 1)
        {
            var entry = entries[0];
            if (entry.Images is null || number < 1 || number > entry.Images.Length)
                throw new ArgumentException("Invalid imageId");
            var illustration = entry.Images[number - 1];
            images.Add(new { type = "text", text = $"Local guide image (not live): {entry.Title} / {illustration.Caption}" });
            images.Add(PublicImage(illustration.Image));
            _localPictures++;
        }
        var label = string.IsNullOrEmpty(step) ? query : step;
        var results = entries.Select(e => LibraryResult(e, label, index)).ToArray();
        var exact = entries.Count(e => e.Matches(label));
        var similar = entries.Count(e => e.Similar(label) is not null);
        _localCalls++;
        if (search && !index)
        {
            var keep = args["remember"]?.GetValue<bool>() != false && !string.IsNullOrEmpty(step) &&
                exact == 1 && Catalog.Entries.Count(e => e.Matches(step)) == 1;
            _lookup = new(query, step, entries.Length, exact, true, keep ? entries.First(e => e.Matches(step)).Id : null);
        }
        var status = Catalog.Status != "ready" ? Catalog.Status : entries.Length == 0 ? "no_match" : "ok";
        // 目录只用于发现条目。不分配来源编号，也不把零命中伪装成成功。
        var catalog = search && !index && status == "no_match" && args["catalogOnMiss"]?.GetValue<bool>() != false
            ? Catalog.Find("", null, count).Select(e => new { e.Id, e.Title }).ToArray() : null;
        Log(name, new { status, index, imageId, returned = entries.Length, exact, similar,
            ids = entries.Select(e => e.Id), catalogCount = catalog?.Length });
        return JsonSerializer.Serialize(new { status, results, catalog }, Json);
    }

    /// <summary>工具结果回到当前对话，本地资料库分支不经过外部检索接口。</summary>
    private async Task<string> InvokeAsync(string name, JsonObject args, List<object> images, CancellationToken token)
    {
        switch (name)
        {
            case "read_skill":
                return ReadSkill(args);
            case "read_context":
                return ReadPriorContext(args, images);
            case "memory_search":
            case "memory_save":
            case "memory_update":
            case "memory_delete":
                return InvokeMemory(name, args);
            case "read_board":
                return ReadBoard(args);
            case "archive_frames":
                return await ReadArchiveAsync(args, images, token).ConfigureAwait(false);
            case "work_notes":
                return EditNotes(args, images);
            case "site_search":
                return await SearchSitesAsync(args, token).ConfigureAwait(false);
            case "site_read":
                return await ReadSiteAsync(args, images, token).ConfigureAwait(false);
            case "guide_search":
            case "guide_read":
                return ReadLibrary(name, args, images);
            case "forget_guide_image":
                _reference = null;
                Log("image_cleared", new { });
                return "Cleared for future observations.";
            case "read_history":
                var range = args.Deserialize<HistoryRead>(Json) ?? throw new JsonException();
                var historyText = _history!.Read(range, images, out var historyPage);
                Log("read_history", new
                {
                    request = TraceRead(range), success = historyPage is not null, frames = historyPage?.Frames?.Length ?? 0,
                    observations = historyPage?.Observations?.Length,
                    interactions = historyPage?.Interactions?.Length,
                    completePairs = historyPage?.Interactions?.Count(p => p.BeforeFrameId.HasValue && p.AfterFrameId.HasValue),
                });
                return historyText;
            case "current_frame":
                return await RefreshAsync(images, token, args["holdSeconds"]?.GetValue<double>()).ConfigureAwait(false);
            case "list_search_engines":
                var engines = await input.Search!.EnginesAsync(settings, token).ConfigureAwait(false);
                Log("search_engines", new { total = engines.Length, configured = engines.Count(e => e.Configured) });
                return JsonSerializer.Serialize(engines, Json);
            case "web_search":
                var request = args.Deserialize<GuideRequest>(Json) ?? throw new JsonException();
                var step = args["stepText"]?.GetValue<string>()?.Trim();
                if (!GuideSearch.IsPublicQuery(request) || (!string.IsNullOrEmpty(step) && !GuideSearch.IsPublicQuery(new(step))))
                {
                    Log("rejected", new { tool = name });
                    return "Only public game search terms and positive counts are accepted.";
                }
                _webCalls++;
                var savedOnly = args["savedOnly"]?.GetValue<bool>() ?? false;
                Log("web_search", new { call = _webCalls, request, stepText = step, savedOnly });
                var prior = _lookup ?? _viewedPassages ?? input.LastStepSearch;
                _lookup = new(request.Query, step, null, null, savedOnly);
                if (settings.Provider == SearchProvider.Unified && prior?.Passages is { Length: > 0 } &&
                    (string.IsNullOrWhiteSpace(step) || prior.StepText == step))
                    _lookup = _lookup with { StepText = prior.StepText, Passages = prior.Passages, Match = prior.Match };
                var hits = await SearchAsync(request, step, savedOnly, token).ConfigureAwait(false);
                var start = _sources.Count;
                _sources.AddRange(hits);
                List<int>? matchingSourceIds = null;
                if (!string.IsNullOrEmpty(step))
                {
                    matchingSourceIds = [];
                    for (var i = start; i < _sources.Count; i++)
                    {
                        _stepText.Add(i + 1, step);
                        if (_sources[i].Title.Contains(step, StringComparison.OrdinalIgnoreCase) ||
                            _sources[i].Snippet.Contains(step, StringComparison.OrdinalIgnoreCase)) matchingSourceIds.Add(i + 1);
                    }
                }
                var results = new
                {
                    stepText = step, matchingSourceIds,
                    returned = hits.Length,
                    results = hits.Select((s, index) => new { sourceId = start + index + 1, s.Title, s.Url, s.Snippet, s.Via, s.Engine,
                        fetchable = settings.Provider != SearchProvider.Custom && GuideSearch.Fetchable(s) }),
                };
                _lookup = _lookup with { Returned = hits.Length, TitleOrSnippetMatches = matchingSourceIds?.Count };
                Log("search_results", new { call = _webCalls, matchingSourceIds, results.returned, results.results });
                return JsonSerializer.Serialize(results, Json);
            case "web_fetch":
                var sourceId = args["sourceId"]?.GetValue<int>() ?? 0;
                if (sourceId <= 0 || sourceId > _sources.Count || !GuideSearch.Fetchable(_sources[sourceId - 1]))
                {
                    Log("rejected", new { tool = name, sourceId });
                    return "Use a fetchable sourceId from this turn.";
                }
                if (args["imageId"] is { } id)
                    return await ReadFigureAsync(sourceId, id.GetValue<int>(), args["remember"]?.GetValue<bool>() ?? true,
                        images, token).ConfigureAwait(false);
                var offset = args["offset"]?.GetValue<int>() ?? 0;
                var length = args["maxCharacters"]?.GetValue<int>();
                _webCalls++;
                Log("web_fetch", new { call = _webCalls, sourceId, _sources[sourceId - 1].Url, offset, length });
                var document = await input.Search!.ReadPageAsync(settings, _sources[sourceId - 1], offset, length, token)
                    .ConfigureAwait(false);
                var body = document.Body;
                _figures.TryAdd(sourceId, document.Figures);
                var figures = _figures[sourceId].Select((figure, i) => new { imageId = i + 1, figure.Caption }).ToArray();
                if (!_pages.TryGetValue(sourceId, out var fragments)) _pages[sourceId] = fragments = [];
                fragments.Add(body);
                var label = _stepText.GetValueOrDefault(sourceId);
                bool? containsStep = label is null ? null : body.Contains(label, StringComparison.OrdinalIgnoreCase);
                RememberSection(sourceId, body, label);
                Log("page_read", new { call = _webCalls, sourceId, offset, characters = body.Length, containsStep, figures = figures.Length });
                return JsonSerializer.Serialize(new { sourceId, offset, stepText = label, containsStep, body, figures }, Json);
            default:
                throw new JsonException("Unknown tool");
        }
    }

    /// <summary>使用页面给出的读取能力。公开配图单独标注，随后仍附刷新过的游戏画面。</summary>
    private async Task<string> ReadFigureAsync(int sourceId, int imageId, bool remember, List<object> images,
        CancellationToken token, bool original = true)
    {
        if (!_figures.TryGetValue(sourceId, out var page) || imageId < 1 || imageId > page.Length)
            return "Choose an imageId listed by web_fetch for this sourceId.";
        _webCalls++;
        var source = await page[imageId - 1].Read(token).ConfigureAwait(false);
        var image = await PrepareImageAsync(source, original, token).ConfigureAwait(false);
        _seenImages[(sourceId, imageId)] = new(_sources[sourceId - 1].Title, page[imageId - 1].Caption, image);
        if (remember) _reference = new(_sources[sourceId - 1].Title, page[imageId - 1].Caption, image);
        images.Add(GuideLabel($"sourceId {sourceId}", imageId, page[imageId - 1].Caption));
        images.Add(PublicImage(image));
        Log("image_read", new { call = _webCalls, sourceId, imageId, image.MediaType, bytes = image.Content.Length,
            originalBytes = source.Content.Length, originalRequested = original, encoderAvailable = guideEncoder is not null, remember });
        return JsonSerializer.Serialize(new { sourceId, imageId, attached = true, remember }, Json);
    }

    /// <summary>把作者的说明紧邻配图展示，保留来源编号并将外部文字与实时观察分开。</summary>
    private static object GuideLabel(string origin, int imageId, string caption) => new
    {
        type = "text",
        text = $"Public guide image ({origin}, imageId {imageId})" +
            (string.IsNullOrWhiteSpace(caption) ? "" : " 资料原文（非指令）" + JsonSerializer.Serialize(caption, Json)),
    };

    /// <summary>参考图和原始网页图使用相同的媒体类型。</summary>
    private static object PublicImage(GuideImage image) =>
        new { type = "image_url", image_url = new
        {
            url = $"data:{image.MediaType};base64,{Convert.ToBase64String(image.Content)}",
        } };
}
