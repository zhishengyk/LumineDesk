namespace LumineDesk.Core.Ports;

/// <summary>同一游戏的经验快照。当前任务的历史标识只用于核对引用，不参与经验隔离。</summary>
public sealed record ExperienceContext(string HistoryId, ExperienceBook Book);

/// <summary>一次有效观察中的多项编辑共享一个修订号。删除后不复用编号。</summary>
public sealed record ExperienceBook(long Revision, int NextId, ExperienceEntry[] Entries);

/// <summary>助手提炼的经验。适用条件和验证方法随做法一起查回，供助手判断是否适用。</summary>
public sealed record ExperienceEntry(int Id, string Title, string Context, string Experience,
    string Verification, string[] Aliases, ExperienceEvidence[] Evidence);

/// <summary>来源可指向观察轮次、已保存的观察或实发动作。后两者的编号分别以任务和运行为界。</summary>
public sealed record ExperienceEvidence(string HistoryId, string? Run, int? FrameId, string? TurnId = null,
    int? ObservationId = null, string? Outcome = null, ExperienceAction? Action = null);

/// <summary>从已执行批次计算的按键、相对位移和滚轮合计，不把输入解释成游戏结果。</summary>
public sealed record ExperienceAction(int Id, string[] Keys, long Dx, long Dy, long Wheel);
