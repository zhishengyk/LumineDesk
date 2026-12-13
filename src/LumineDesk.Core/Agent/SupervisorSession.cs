using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;
using LumineDesk.Core.Telemetry;

namespace LumineDesk.Core.Agent;

/// <summary>供设置面板轮询的只读结果。消息中不包含凭据或原始 HTTP 响应。</summary>
public sealed record SupervisorStatus(string Phase, bool ObserveOnly = false, string Objective = "",
    string Evidence = "", string Plan = "", string Hint = "", string Outcome = "",
    string Search = "", GuideSource[]? Sources = null, int Delivered = 0, bool MemoryError = false);

/// <summary>每次游戏会话独立的助手。停用、接管与上下文重置都丢掉整个旧工作者。</summary>
public sealed class SupervisorSession : IAgentMonitor, IDisposable
{
    /// <summary>会话的不可变依赖和目标。</summary>
    private readonly SupervisorContext _context;

    /// <summary>状态变化和界面配置的同步门，不保护任何文件或网络操作。</summary>
    private readonly object _gate = new();

    /// <summary>最近一次配置快照。</summary>
    private SupervisorSettings _settings;

    /// <summary>仅在正常运行阶段接收游戏帧。</summary>
    private bool _running;

    /// <summary>会话关闭后忽略任何迟到通知。</summary>
    private bool _disposed;

    /// <summary>工作者的引用也是本次运行阶段的标识。</summary>
    private volatile SupervisorWorker? _worker;

    /// <summary>切到设置窗口时仍可查看上一次观察，旧建议不会再进入请求。</summary>
    private volatile SupervisorStatus _last = new("idle");

    /// <summary>准备会话，等待主循环报告已开始。</summary>
    internal SupervisorSession(SupervisorContext context, SupervisorSettings settings)
    {
        _context = context;
        _settings = settings.Copy();
    }

    /// <summary>无需取得协调线程的锁即可读取最新结果。</summary>
    public SupervisorStatus Status => _worker?.Status ?? _last;

    /// <summary>运行中更新总开关、检索方式或连接参数。</summary>
    public void Configure(SupervisorSettings settings)
    {
        lock (_gate)
        {
            _settings = settings.Copy();
            Restart();
            _last = new("idle");
        }
    }

    /// <summary>切换用户接管、焦点或上下文时，取消旧网络请求和提示。</summary>
    public void OnStatus(AgentStatus status)
    {
        lock (_gate)
        {
            var running = status.State == AgentState.Running;
            if (running != _running)
            {
                _running = running;
                Restart();
            }
        }
    }

    /// <summary>在同步门内只交换引用并安排后台工作。</summary>
    private void Restart()
    {
        var old = _worker;
        _worker = null;
        if (old is not null)
        {
            _last = old.Status with { Phase = "idle" };
        }

        old?.Stop();
        if (!_disposed && _running && _settings.Enabled && _settings.Ready && !_context.Stop.IsCancellationRequested)
        {
            _worker = new SupervisorWorker(_context, _settings);
        }
    }

    /// <summary>重用已编码图像，签名失败时单独跳过助手，不影响主请求。</summary>
    internal AdvisorHint? Observe(IFrameLease frame, IFrameEncoder encoder, byte[] jpeg)
    {
        var worker = _worker;
        if (worker is null || !worker.NeedsFrame)
        {
            return null;
        }

        try
        {
            return worker.Offer(jpeg, encoder.ComputeSignature(frame));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>只有相应模型请求成功返回才记为已送达。</summary>
    internal void Acknowledge(AdvisorHint hint) => _worker?.Acknowledge(hint);

    /// <inheritdoc />
    public void OnActionStarted(int observationIndex, IReadOnlyList<ActionSlice> action) => _worker?.RememberAction(action);

    /// <inheritdoc />
    public void OnRecord(JsonObject record) { }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Restart();
        }
    }
}

/// <summary>每个动作会话的只读依赖。采样间隔可在回放测试时缩短。</summary>
internal sealed record SupervisorContext(IAdvisorModel Model, IGuideSearch Search, ITaskMemory Memory,
    IClock Clock, string Game, string Goal, bool CanAppend, bool CanReplan, CancellationToken Stop, int IntervalMs = 4000);
