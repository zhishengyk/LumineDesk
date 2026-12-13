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

/// <summary>单次观察的只读输入。图像只在内存中短暂共享。</summary>
public sealed record AdvisorInput(string Game, string Goal, byte[] Jpeg, string[] Actions,
    ProgressNote[] Recent, GuideSource[] Sources);

/// <summary>视觉模型判断的当前阶段、证据、下一步和可验证的结果。</summary>
public sealed record Assessment(string State, string Objective, string Evidence, string Plan,
    string Hint, string Expected, string Query, int[] Citations, string Outcome);

/// <summary>持久化摘要，不记录密钥、图片或完整模型回复。</summary>
public sealed record ProgressNote(string Objective, string Evidence, string Plan, string Attempt,
    string Expected, string Outcome, string State);

/// <summary>待附加到本轮图像之后的单次提示。</summary>
public sealed record AdvisorHint(string Text, bool Replan);

/// <summary>搜索服务提供的链接与摘要。</summary>
public sealed record GuideSource(string Title, string Url, string Snippet);

/// <summary>按公开检索词查询资料，不接收画面或动作历史。</summary>
public interface IGuideSearch
{
    /// <summary>返回带有可核查来源的检索结果。</summary>
    Task<GuideSource[]> FindAsync(SupervisorSettings options, string query, CancellationToken token);
}

/// <summary>按任务隔离的进度摘要存储，调用方在后台线程访问。</summary>
public interface ITaskMemory
{
    /// <summary>读取有限的历史。</summary>
    ProgressNote[] Load(string scope);

    /// <summary>原子更新进度。</summary>
    void Save(string scope, ProgressNote[] notes, CancellationToken token);
}
