using LumineDesk.Core.Configuration;

namespace LumineDesk.Core.Ports;

/// <summary>只读观察与决策接口，不暴露任何游戏输入能力。</summary>
public interface IAdvisorModel
{
    /// <summary>根据当前帧、历史与可选资料判断进展。</summary>
    Task<Assessment> AssessAsync(SupervisorSettings options, AdvisorInput input, CancellationToken token);

    /// <summary>用合成图验证视觉和结构化回复。</summary>
    Task<bool> ProbeAsync(SupervisorSettings options, CancellationToken token);
}

/// <summary>一次性调用可直接分析。持续运行由同一助手先观察，明确受阻时另开诊断，送达后单独核验。</summary>
public enum AdvisorPhase
{
    /// <summary>独立调用，不依赖持续采样循环。</summary>
    Standalone,
    /// <summary>低频观察，可报告停滞。</summary>
    Watch,
    /// <summary>核验已送达建议的实际结果。</summary>
    Verify,
    /// <summary>在新画面和独立对话中分析卡点。</summary>
    Diagnose,
}

/// <summary>单次观察的输入。PreviousReviewSeconds 是上次观察耗时。仅启用定时等待时可以申请暂停输入并刷新画面。</summary>
public sealed record AdvisorInput(string Game, string Goal, byte[] Jpeg, IAdvisorHistory? History = null,
    HistoryRead[]? Prefetch = null, int FrameId = 0, double At = 0, IGuideSearch? Search = null,
    Func<CancellationToken, Task<AdvisorView>>? Refresh = null, bool CanAppend = true, bool CanReplan = true,
    string TrackedTask = "", string Prerequisite = "", DecisionRecord[]? NewDecisions = null,
    ProgressNote? PreviousObservation = null, ProgressNote? LastDelivery = null, double WaitRemainingSeconds = 0,
    GuideReference? GuideReference = null, IReadOnlyCollection<Guid>? GuideRuns = null,
    ProgressNote? LastFailedAttempt = null, int? TrackedTaskFrameId = null, string? SessionReference = null,
    TaskOrigin? TaskStart = null, EarlierView? ClosestEarlierView = null, bool AllowReferenceUpdates = false,
    GuideLookup? LastStepSearch = null, string? StepMemory = null, int StepDeliveries = 0,
    SiteMatch? PreviousSiteMatch = null, PriorStep? UnverifiedStep = null, double? PreviousReviewSeconds = null,
    Func<double, CancellationToken, Task<AdvisorView>>? RefreshWithHold = null, string? SessionMemory = null,
    InputReviewResult? InputReview = null, ExperienceContext? Experiences = null,
    WorkingNote[]? WorkingNotes = null, AdvisorPhase Phase = AdvisorPhase.Standalone,
    TaskMarker? PreviousTask = null, StallReport? ReportedStall = null, HandoffStatus? LastHandoff = null,
    PendingGoal? PendingGoal = null, TaskFocus? ActiveTask = null, SceneObject[]? Board = null,
    Func<GameStep, CancellationToken, Task<StepReceipt>>? Intervene = null, bool Resuming = false,
    EarlierTransition? PriorTransition = null, bool DiagnosisPaused = false,
    IReadOnlyList<SceneChange>? BoardHistory = null, AdvisorControl? Control = null);

/// <summary>同一任务曾经切换步骤的原始记录索引。仅标注变化，结果由模型回看判断。</summary>
public sealed record EarlierTransition(string Run, string Step, int EntryFrame, int LastFrame,
    int ChangedFrame, string NextStep, int ObservationId, IReadOnlyDictionary<string, int>? InputFrames);

/// <summary>按固定参照物区分对象。实际状态与攻略目标分开，帧号用于回看最近一次实测。</summary>
public sealed record SceneObject(string Id, string Observed, int Frame, string Target = "", string Avoid = "",
    string? Name = null, string[]? Aliases = null, SceneTest? Test = null, string? Check = null, bool Background = false);

/// <summary>助手的可检验假设。结论的依据帧与开始验证的帧分开记录。</summary>
public sealed record SceneTest(string Claim, string Predict, int Started, string Status = "pending",
    string? Evidence = null, int? Checked = null);

/// <summary>仅记录输入通道实际返回的编号或拒绝原因。预期效果始终由助手另行核对。</summary>
public sealed record SceneInput(int Source, GameStep Step, string Expected, int? Executed, string? Rejected);

/// <summary>本步骤中一次对象版本、删除或执行回执。关联旧编号便于合并后追溯。</summary>
public sealed record SceneChange(int Frame, string Kind, SceneObject Item, SceneInput? Receipt = null);

/// <summary>工具提交的操作意图。执行编号、所据帧和结果帧由工作者填写。</summary>
public sealed record StepIntent(string Expected, string? ReleaseWhen, bool ReviseRelease);

/// <summary>单局接管的最近回执。仅在内存保留一对核验图，不序列化原始 JPEG。</summary>
public sealed record AdvisorControl(int StartFrame, double StartedAt, string? ReleaseWhen = null,
    int ExecutedBatches = 0, SceneInput? LastInput = null, int? ResultFrame = null, bool Expired = false,
    double ElapsedSeconds = 0)
{
    /// <summary>最近一次请求依据的画面。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public HistoryFrame? Before { get; init; }

    /// <summary>本次请求完成后采集的第一张核验画面。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public HistoryFrame? After { get; init; }
}

/// <summary>一次局部游戏操作。可选参数只描述本次移动时间、滚轮格数或相对视角。</summary>
public sealed record GameStep(string Op, int Amount = 0, int Dx = 0, int Dy = 0)
{
    /// <summary>只有 burst 能携带一层短动作。整个序列共用同一个现场校验、执行编号和回看帧。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GameStep[]? Actions { get; init; }

    /// <summary>只供接管回执记录，不属于动作协议或本地输入。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public StepIntent? Intent { get; init; }
}

/// <summary>执行编号来自已经提交的动作日志，View 是其后的现场，拒绝和取景都没有执行编号。</summary>
public sealed record StepReceipt(AdvisorView View, int? Executed, string? Rejected = null, AdvisorControl? Control = null);

/// <summary>助手确认的一条任务线。保留独立的完成条件、最近进度、依据及可回查的局号和帧号。</summary>
public sealed record TaskFocus(string Action, string Name, string Checkpoint, string FinishWhen,
    string Evidence, string? Run, int FrameId);

/// <summary>助手要继续核对的本局目标。原始画面依据与最近一次观察到的结果分开保存。</summary>
public sealed record PendingGoal(string Objective, int SourceFrameId, string Evidence, string Expected,
    int CheckedFrameId, string Actual, string Status = "pending");

/// <summary>仅描述最近一条建议的传递情况。到达模型与实际执行分开核对。</summary>
public sealed record HandoffStatus(string? TurnId, int SourceFrameId, int CheckedFrameId, string Status, string? Reason);

/// <summary>这一次请助手调查的现象，不包含旧方案或攻略。</summary>
public sealed record StallReport(int FrameId, double At, string Evidence);

/// <summary>本次运行的助手笔记。事实、假设和失败由模型标注，攻略引文核对原文。图片只在多模态字段传送。</summary>
public sealed record WorkingNote(string Key, string Kind, string Text, string Step, int FrameId,
    string? Title = null, string? Url = null, string? Quote = null, string? Caption = null,
    [property: System.Text.Json.Serialization.JsonIgnore] GuideImage? Image = null, bool Attach = false,
    string? BeforeQuote = null)
{
    /// <summary>即使配图没有常驻，仍可以按笔记名读取。</summary>
    public bool HasImage => Image is not null;
}

/// <summary>一次按输入提前复查的请求，暂停时长为零时只提前观察。</summary>
public sealed record InputReviewRequest(string Key, double HoldSeconds);

/// <summary>只在下一轮提供。ActionId 是预约生效后的命中，DuringReviewActionId 是答复之前已发生的输入。超时则均为空。</summary>
public sealed record InputReviewResult(string Key, int? ActionId, int? DuringReviewActionId = null);

/// <summary>其他运行中进入某一步时记录的任务原文和当时的依据，不代表本局已确认。</summary>
public sealed record PriorStep(string StepText, string Reason, double At);

/// <summary>上次不同的任务记录，仅保留文字和原图索引，不带历史推断。</summary>
public sealed record TaskMarker(string StepText, string Run, int FrameId);

/// <summary>助手本步最近发出的公开查询。可选的本地编号只关联助手明确检索的步骤原文。</summary>
public sealed record GuideLookup(string Query, string? StepText, int? Returned, int? TitleOrSnippetMatches,
    bool SavedOnly, string? LibraryEntryId = null,
    [property: System.Text.Json.Serialization.JsonIgnore] SiteMatch? Match = null,
    [property: System.Text.Json.Serialization.JsonIgnore] SitePassage[]? Passages = null);

/// <summary>仅供助手在同一步比对当前画面和命中段落。配图只保留本节可信读取能力，图片字节不跨轮。</summary>
public sealed record SitePassage(string Title, string Text, bool Exact,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyDictionary<int, GuideFigure>? Figures = null,
    IReadOnlyDictionary<int, int>? ImageReads = null,
    [property: System.Text.Json.Serialization.JsonIgnore] SiteContinuation? Following = null,
    string? Url = null);

/// <summary>命中图文后紧接的段落，可能属于另一阶段。仅在助手请求展开该节时展示。</summary>
public sealed record SiteContinuation(string Text,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyDictionary<int, GuideFigure>? Figures);

/// <summary>相似历史画面的文字索引与已送达的建议。亮度差越小越相似，不证明处于同一场景。</summary>
public sealed record EarlierView(int ObservationId, int? FrameId, double SecondsAgo, double MeanPixelDifference,
    string Evidence, string? Delivered, string? Expected, string? Outcome, string? OutcomeEvidence);

/// <summary>本局首次追踪当前任务的时间、观察和当时报告的进展。仅作历史对照，独立于可淘汰的图像缓存。</summary>
public sealed record TaskOrigin(int FrameId, double At, string Evidence, string? GoalChangeAtStart = null);

/// <summary>模型明确提交的本局任务变更。Task 包含任务名、阶段和目的地，空字符串表示已结束，Reason 记录画面依据。</summary>
public sealed record TaskUpdate(string Task, string Reason, string? Prerequisite = null);

/// <summary>刷新时的画面和历史目录。区分单次取图等待、实际输入等待和本轮已用时，单位为秒。</summary>
public sealed record AdvisorView(byte[] Jpeg, int FrameId, double At, IAdvisorHistory History,
    EarlierView? ClosestEarlierView = null, double? HoldRemainingSeconds = null,
    double WaitRemainingSeconds = 0, double ReviewElapsedSeconds = 0);

/// <summary>视觉模型判断的当前阶段、证据、下一步和可验证的结果。</summary>
public sealed record Assessment(string State, string Objective, string Evidence, string Plan,
    string Hint, string Expected, string Outcome, HistoryRead[]? NextRead = null, int ReadCount = 0,
    bool Replan = true, GuideSource[]? Sources = null, int SearchCount = 0, double? NextObservationSeconds = null,
    TaskUpdate? TaskUpdate = null, string? TurnId = null, GuideCitation[]? Citations = null, double? WaitSeconds = null,
    GuideReference? GuideReference = null, string? GoalChange = null, double? ReviewHoldSeconds = null,
    GuideLookup? Lookup = null, string? StepMemory = null, string? SessionMemory = null,
    InputReviewRequest? ReviewOnInput = null, ExperienceBook? ExperienceChanges = null,
    WorkingNote[]? WorkingNotes = null, bool RequestDiagnosis = false, PendingGoal? GoalUpdate = null,
    TaskFocus? FocusUpdate = null, SceneObject[]? Board = null, bool PauseForDiagnosis = false,
    SceneChange[]? BoardEdits = null, string? ReleaseControl = null);

/// <summary>持久化摘要。建议的 SourceFrameId 记录助手依据的最后一帧，FrameId 记录实际交接帧。两者都不保存图片。</summary>
public sealed record ProgressNote(string Objective, string Evidence, string Plan, string Attempt,
    string Expected, string Outcome, string State, double At = 0, int? FrameId = null, string? Run = null,
    TaskUpdate? TaskUpdate = null, string? TurnId = null, GuideCitation[]? Citations = null, string? GoalChange = null,
    int? SourceFrameId = null, double? SourceAt = null, TaskFocus? FocusUpdate = null,
    IReadOnlyDictionary<string, int>? InputFrames = null);

/// <summary>仅保留实际匹配的原文。匹配不代表来源与任务相关，缺少引文时匹配状态为空。</summary>
public sealed record GuideCitation(string Title, string Url, string? Quote, bool? QuoteFound);

/// <summary>待附加到本轮图像之后的单次提示。</summary>
public sealed record AdvisorHint(string Text, bool Replan, string? TurnId = null);

/// <summary>搜索服务提供的链接与摘要。</summary>
public sealed record GuideSource(string Title, string Url, string Snippet, string Via = "", string? Engine = null);

/// <summary>正文和可按需调取的公开插图。正文的分段坐标不受插图影响。</summary>
public sealed record GuidePage(string Body, GuideFigure[] Figures);

/// <summary>插图只由读取原页的服务按需获取，不允许助手提供网络地址。</summary>
public sealed record GuideFigure(string Caption, Func<CancellationToken, Task<GuideImage>> Read);

/// <summary>最近选取的公开配图。只传给同一工作者的下一次观察，不复用本轮来源编号。</summary>
public sealed record GuideReference(string Title, string Caption, GuideImage Image);

/// <summary>已验证类型的公开网页图片，保留在助手内存中。</summary>
public sealed record GuideImage(string MediaType, byte[] Content);

/// <summary>所有检索参数由模型选择。未指定数量时沿用所选服务的默认值。</summary>
public sealed record GuideRequest(string Query, int? Count = null, string? Objective = null, int? Page = null,
    int? Depth = null, string[]? Engines = null, string? Route = null);

/// <summary>本机插件公开的网页搜索引擎和配置条件。只传变量名，不含变量值。</summary>
public sealed record GuideEngine(string Id, string Mode, bool Configured, string[] Requirements);

/// <summary>助手按需指定站点、公开游戏词、原文和分页。未指定站点时可联查。</summary>
public sealed record SiteQuery(string? Query = null, string? StepText = null, string? Site = null,
    int? Count = null, int? Page = null,
    [property: System.Text.Json.Serialization.JsonIgnore] SiteMatch? Previous = null);

/// <summary>本局联查候选的标题、系列、排列依据和同名数量，不持有正文、链接或读取权限。</summary>
public sealed record SiteMatch(string Title, string? Series, string Basis, int StepCandidates);

/// <summary>仅限当次观察的文章。正文可由站点查询自带，也可按助手要求再读取。</summary>
public sealed record SiteArticle(GuideSource Source, Func<CancellationToken, Task<GuidePage>> Read,
    string? RelatedLine = null, bool HasSection = false,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyDictionary<int, GuideFigure>? SectionFigures = null,
    int? FigureCount = null,
    [property: System.Text.Json.Serialization.JsonIgnore] SiteContinuation? Following = null);

/// <summary>各站状态分别返回，保留另一站已经获得的结果。</summary>
public sealed record SiteResults(SiteArticle[] Articles, string WikiStatus, string ForumStatus, SiteMatch? Match)
{
    /// <summary>从本次词条关联区获得的系列名，缺失时不沿用旧值。</summary>
    public string? Series => Match?.Series;
}

/// <summary>按公开检索词查询资料，不接收画面或动作历史。</summary>
public interface IGuideSearch
{
    /// <summary>查询指定的攻略社区，与通用网页搜索和本地检索隔离。</summary>
    Task<SiteResults> QuerySitesAsync(SupervisorSettings options, SiteQuery query, CancellationToken token)
        => throw new NotSupportedException();

    /// <summary>列出引擎选择条件，不进行实际搜索。</summary>
    Task<GuideEngine[]> EnginesAsync(SupervisorSettings options, CancellationToken token) =>
        Task.FromResult(Array.Empty<GuideEngine>());

    /// <summary>返回带有可核查来源的检索结果。</summary>
    Task<GuideSource[]> FindAsync(SupervisorSettings options, GuideRequest request, CancellationToken token);

    /// <summary>只读取本轮已返回的搜索结果，选择支持正文接口的服务时才提供。</summary>
    Task<string> FetchAsync(SupervisorSettings options, GuideSource source, int offset, int? maxCharacters,
        CancellationToken token) => throw new NotSupportedException();

    /// <summary>取正文及其插图索引，兼容只提供纯文字的服务。</summary>
    async Task<GuidePage> ReadPageAsync(SupervisorSettings options, GuideSource source, int offset, int? maxCharacters,
        CancellationToken token) => new(await FetchAsync(options, source, offset, maxCharacters, token).ConfigureAwait(false), []);
}

/// <summary>按任务隔离的进度摘要存储，调用方在后台线程访问。</summary>
public interface ITaskMemory
{
    /// <summary>恢复该任务已保存的观察及尝试。</summary>
    ProgressNote[] Load(string scope);

    /// <summary>追加观察或按序号更新一条已有尝试。</summary>
    void Append(string scope, int id, ProgressNote note, CancellationToken token);

    /// <summary>加载同一游戏的经验，并标识当前可查的观察历史。</summary>
    ExperienceContext LoadExperiences(string game, string scope);

    /// <summary>仅当磁盘版本与本轮读取的版本一致时提交整轮的经验编辑。</summary>
    void SaveExperiences(string game, ExperienceBook changes, CancellationToken token);
}
