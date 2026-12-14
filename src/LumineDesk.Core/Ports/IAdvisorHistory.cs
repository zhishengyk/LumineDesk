using LumineDesk.Core.Protocol;

namespace LumineDesk.Core.Ports;

/// <summary>模型只能读取当前观察的历史快照，不接受文件名、脚本或网址。</summary>
public interface IAdvisorHistory
{
    /// <summary>可用的历史种类、数量和编号范围。</summary>
    HistoryIndex Index { get; }

    /// <summary>当前图的短时对照，只在本段有连续的历史图时返回。</summary>
    MotionComparison? Comparison => null;

    /// <summary>从新到旧读取一页，游标指向本页最后一项。</summary>
    HistoryPage Read(HistoryRead request);
}

/// <summary>由观察模型指定条数、排他上界或确切编号，观察记录还可按原文片段和当时记录的结果筛选。</summary>
public sealed record HistoryRead(string Kind, int Count, int? Before = null, int[]? Ids = null,
    string? Key = null, double? AfterSeconds = null, string? Find = null, string? Outcome = null);

/// <summary>同一次运行中，帧、动作和决策共用编号。观察跨运行独立编号。</summary>
public sealed record HistoryIndex(string Run, HistoryRange Actions, HistoryRange Decisions,
    HistoryRange Observations, HistoryRange Frames, IReadOnlyDictionary<string, int>? LastExecutedKeyFrame = null);

/// <summary>历史表可能稀疏，不假设连续编号。</summary>
public sealed record HistoryRange(int Count, int? First, int? Last);

/// <summary>批次已实际执行，保留按时间排列的键、相对鼠标位移和滚轮切片。</summary>
public sealed record ExecutedBatch(int Id, double At, double? End, IReadOnlyList<ActionSlice> Slices,
    string[]? ExtendedKeys = null, double? ExtensionMs = null, string[]? RetainedKeys = null,
    string[]? InterruptedFromPrevious = null);

/// <summary>前一张参照图和两帧之间完整执行的输入。滚轮格数分方向累计，鼠标位移不能换算成角色距离。</summary>
public sealed record MotionComparison(HistoryFrame Earlier, double ElapsedSeconds, int CompletedBatches,
    long MouseDx, long MouseDy, string[] Keys, long WheelUp = 0, long WheelDown = 0);

/// <summary>游戏模型输出的决策文字，执行结果与计划分开表示。</summary>
public sealed record DecisionRecord(int Id, double At, string Text, string Status);

/// <summary>用持久编号查找对应的观察或尝试。</summary>
public sealed record ObservationRecord(int Id, ProgressNote Note);

/// <summary>历史图片只作为多模态输入发送，严禁写入摘要或重复序列化进文本。</summary>
public sealed record HistoryFrame(int Id, double At, byte[] Jpeg);

/// <summary>交互首末批次及前后帧。按键统计实际含键切片数，快照末尾仍按住时省略结束时间。滚轮单列格数。</summary>
public sealed record InteractionView(int ActionId, string Key, double StartedAt, double? FinishedAt,
    int? BeforeFrameId, int? AfterFrameId, long? WheelClicks = null, int? LastActionId = null, int? HeldSlices = null);

/// <summary>只填充请求的表。编号未命中时返回空页和缺失列表。</summary>
public sealed record HistoryPage(string Kind, int? NextBefore, int[] Missing, ExecutedBatch[]? Actions = null,
    DecisionRecord[]? Decisions = null, ObservationRecord[]? Observations = null, HistoryFrame[]? Frames = null,
    InteractionView[]? Interactions = null);
