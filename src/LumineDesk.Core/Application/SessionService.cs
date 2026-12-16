using System.Text.Json.Nodes;
using LumineDesk.Core.Agent;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Prompts;
using LumineDesk.Core.Telemetry;
using Microsoft.Extensions.Logging;

namespace LumineDesk.Core.Application;

/// <summary>
/// 一次运行的创建、启动、停止和收尾（原版 <c>cli.py</c> 的 <c>run_evaluation</c>）。
/// 同一时刻只有一个运行；运行在专用的协调线程上，调用方通过返回的任务得知结束。
/// </summary>
public sealed class SessionService
{
    /// <summary>模型服务工厂。</summary>
    private readonly IModelServerFactory _modelFactory;

    /// <summary>提示词存储。</summary>
    private readonly IPromptRepository _prompts;

    /// <summary>执行日志工厂。</summary>
    private readonly IRunLogFactory _runLogFactory;

    /// <summary>游戏环境工厂。</summary>
    private readonly IGameEnvironmentFactory _environmentFactory;

    /// <summary>系统鼠标设置。</summary>
    private readonly ISystemMouseSettings _mouseSettings;

    /// <summary>状态通知。</summary>
    private readonly IAgentMonitor _monitor;

    /// <summary>时钟。</summary>
    private readonly IClock _clock;

    /// <summary>日志。</summary>
    private readonly ILogger _logger;

    /// <summary>保护 <see cref="_current"/>。</summary>
    private readonly object _lock = new();

    /// <summary>当前运行的停止信号，没有运行时为 null。</summary>
    private StopSignal? _current;

    /// <summary>只读观察、检索与摘要存储，由组合根提供。</summary>
    private readonly IAdvisorModel? _advisor;
    /// <summary>可选的搜索接口。</summary>
    private readonly IGuideSearch? _search;
    /// <summary>任务历史存储。</summary>
    private readonly ITaskMemory? _memory;
    /// <summary>仅在当前会话有效。</summary>
    private volatile SupervisorSession? _supervisor;
    /// <summary>包括会话启动期间的开关更新。</summary>
    private SupervisorSettings? _supervisorSettings;

    /// <summary>设置窗口轮询的只读快照。</summary>
    public SupervisorStatus? SupervisorStatus => _supervisor?.Status;

    /// <summary>实时关闭或切换助手，不重启主推理会话。</summary>
    public void ConfigureSupervisor(SupervisorSettings settings)
    {
        lock (_lock)
        {
            if (_current is not null)
            {
                _supervisorSettings = settings.Copy();
                _supervisor?.Configure(settings);
            }
        }
    }

    /// <summary>创建会话服务。</summary>
    public SessionService(IModelServerFactory modelFactory, IPromptRepository prompts, IRunLogFactory runLogFactory,
        IGameEnvironmentFactory environmentFactory, ISystemMouseSettings mouseSettings, IAgentMonitor monitor,
        IClock clock, ILogger<SessionService> logger, IAdvisorModel? advisor = null,
        IGuideSearch? search = null, ITaskMemory? memory = null)
    {
        _modelFactory = modelFactory;
        _prompts = prompts;
        _runLogFactory = runLogFactory;
        _environmentFactory = environmentFactory;
        _mouseSettings = mouseSettings;
        _monitor = monitor;
        _clock = clock;
        _logger = logger;
        _advisor = advisor;
        _search = search;
        _memory = memory;
    }

    /// <summary>是否有运行正在进行。</summary>
    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _current is not null;
            }
        }
    }

    /// <summary>
    /// 启动一次运行，返回在运行结束时完成的任务。
    /// </summary>
    /// <exception cref="InvalidOperationException">已有运行在进行。</exception>
    public Task<SessionOutcome> StartAsync(SessionRequest request)
    {
        var stop = new StopSignal();
        lock (_lock)
        {
            if (_current is not null)
            {
                stop.Dispose();
                throw new InvalidOperationException("A session is already running");
            }

            _current = stop;
            _supervisorSettings = request.Settings.Supervisor.Copy();
        }

        var completion = new TaskCompletionSource<SessionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var outcome = Run(request, stop);
            lock (_lock)
            {
                _current = null;
                _supervisor = null;
                _supervisorSettings = null;
            }

            stop.Dispose();
            completion.SetResult(outcome);
        })
        {
            Name = "lumine-coordinator",
            IsBackground = true,
        };
        thread.Start();
        return completion.Task;
    }

    /// <summary>请求停止当前运行（热键和界面调用），没有运行时什么也不做。</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _current?.Set();
        }
    }

    /// <summary>在协调线程上执行一次运行。</summary>
    private SessionOutcome Run(SessionRequest request, StopSignal stop)
    {
        _monitor.OnStatus(new AgentStatus(AgentState.Starting, "Preparing"));
        IRunLog? log = null;
        RunEventRecorder? events = null;
        string? logPath = null;
        SessionOutcome outcome;
        try
        {
            var settings = request.Settings;
            var debug = settings.Debug;
            if (debug.MockModelServer || debug.SimulateGame)
            {
                _logger.LogWarning("Debug mode: mock model server {MockServer}, simulated game {SimulatedGame}",
                    debug.MockModelServer, debug.SimulateGame);
            }

            // 1. 本地校验：配置、分辨率参数和窗口，失败时不连接服务。模拟游戏环境不使用真实窗口，不做窗口校验。
            ResolvedGameConfig config;
            try
            {
                config = GameConfigResolver.Resolve(settings, request.Game, request.Instruction);
            }
            catch (ArgumentException exception)
            {
                throw new SessionFailureException(SessionFailureKind.Prompt, exception.Message, exception);
            }

            var frameSize = FrameSize.Parse(settings.Capture.FrameSize);
            if (!debug.SimulateGame && _environmentFactory.ValidateWindow(request.WindowHandle) is { } windowError)
            {
                throw new SessionFailureException(SessionFailureKind.WindowInvalid, windowError);
            }

            _logger.LogInformation("Instruction: {Instruction}", config.Instruction);
            _logger.LogInformation("Keys released at batch handoff: {Keys}",
                config.HandoffReleaseKeys.Count == 0 ? "(none)" : string.Join(", ", config.HandoffReleaseKeys.Order()));
            _logger.LogInformation("Capture: {Mode} game window -> model input {Size}, JPEG quality {Quality}",
                settings.Capture.Mode, frameSize, settings.Capture.JpegQuality);

            log = _runLogFactory.Create(settings.ExecutionDataDirectory, settings.ExecutionDataMaxRuns,
                settings.ExecutionDataMaxMb, out var path);
            logPath = path;

            // 失焦、接管、退避等事件写入旁路文件；循环收到的通知同时转给界面和事件记录器。
            events = new RunEventRecorder(log, _clock);
            IAgentMonitor monitor = new CompositeAgentMonitor(_monitor, events);
            _logger.LogInformation("Execution log: {Path}", logPath);

            // 2. 检查服务、拼出 system prompt，并在控制游戏之前重置服务端上下文。
            using var model = debug.MockModelServer
                ? _modelFactory.CreateMock(debug.MockReasoning)
                : _modelFactory.Create(settings.ModelServer);
            var server = model.CheckServerConfigAsync(stop.Token).GetAwaiter().GetResult();
            log.WriteServerConfig(new JsonObject
            {
                ["timestamp"] = DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz"),
                ["api_url"] = model.ApiUrl,
                ["mode"] = server.Mode.ToProtocolName(),
                ["reasoning"] = server.Mode == ModelMode.Reasoning,
                ["server_config"] = server.Values.DeepClone(),
            });
            _logger.LogInformation("Model server configuration ({Mode} mode): {Config}",
                server.Mode.ToProtocolName(), server.Values.ToJsonString());

            string systemPrompt;
            try
            {
                var template = SystemPromptBuilder.Compose(_prompts.GetGamePrompt(request.Game),
                    _prompts.GetModeEnding(server.Mode, request.Game));
                systemPrompt = SystemPromptBuilder.Fill(template, config.Instruction, server.ReasoningHistoryRounds);
            }
            catch (ArgumentException exception)
            {
                throw new SessionFailureException(SessionFailureKind.Prompt, exception.Message, exception);
            }
            model.ResetAsync(stop.Token).GetAwaiter().GetResult();
            _monitor.OnSessionStarted(new SessionInfo(request.Game, config.Instruction, server.Mode, model.ApiUrl,
                AsInt(server.MaxLen), AsInt(server.ActionWindowFrames), server.ReasoningHistoryRounds,
                server.ForceThinkingSteps, logPath));

            // 3. 绑定游戏环境，修改系统鼠标设置，运行循环。模拟游戏环境不发送输入，也就不需要修改指针设置。
            using var supervisor = CreateSupervisor(server, request.Game, config.Instruction, stop.Token,
                request.AdvisorReference, request.AllowReferenceUpdates);
            if (supervisor is not null)
            {
                monitor = new CompositeAgentMonitor(monitor, supervisor);
            }

            using var environment = _environmentFactory.Create(new GameEnvironmentRequest(request.WindowHandle,
                settings.Capture.Mode, settings.UserTakeover.EffectivePauseSeconds, debug.SimulateGame,
                settings.Capture.JpegQuality));
            using var mouse = debug.SimulateGame ? null : _mouseSettings.Apply();
            var controls = new GameControllerOptions { BlockedClickRegions = config.BlockedClickRegions };
            if (controls.BlockedClickRegions.Count > 0)
                _logger.LogInformation("Blocked click regions: {Count}", controls.BlockedClickRegions.Count);
            using var game = new GameController(controls, environment.Window, environment.Input,
                environment.Frames, environment.Encoder, environment.Waiter, _clock, stop, monitor, _logger);
            var inference = new InferenceStep(model, environment.Encoder, _clock, frameSize, stop, supervisor);
            var loop = new AgentLoop(new AgentLoopOptions
            {
                Instruction = config.Instruction,
                SystemPrompt = systemPrompt,
                MaxSteps = settings.MaxSteps,
                HandoffReleaseKeys = config.HandoffReleaseKeys,
                Continuity = config.Continuity,
                ActionProfile = config.ActionProfile,
            }, game, model, inference, log, environment.Takeover, _clock, monitor, _logger);

            game.SetCursorClip(true);
            loop.Run();
            outcome = new SessionOutcome(SessionEnd.Completed, null, logPath);
        }
        catch (OperationCanceledException) when (stop.IsSet)
        {
            _logger.LogInformation("Stopped. Model-controlled keys and mouse buttons released.");
            outcome = new SessionOutcome(SessionEnd.Stopped, null, logPath);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Session failed: {Message}", exception.Message);
            outcome = new SessionOutcome(SessionEnd.Failed, exception, logPath);
        }

        // 4. 等日志写完；写入失败也算运行失败。
        try
        {
            events?.Complete(outcome.End.ToString().ToLowerInvariant(), outcome.Error?.Message);
            log?.Close();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Execution log writer failed: {Message}", exception.Message);
            outcome = outcome.End == SessionEnd.Failed ? outcome : new SessionOutcome(SessionEnd.Failed, exception, logPath);
        }

        _monitor.OnStatus(outcome.End == SessionEnd.Failed
            ? new AgentStatus(AgentState.Failed, outcome.Error?.Message)
            : new AgentStatus(AgentState.Stopped));
        return outcome;
    }

    /// <summary>只在服务明确声明支持时扩展推理请求。其余服务继续使用原始动作协议。</summary>
    private SupervisorSession? CreateSupervisor(ServerConfig server, string game, string goal, CancellationToken token,
        string? reference, bool allowReferenceUpdates)
    {
        if (_advisor is null || _search is null || _memory is null)
        {
            return null;
        }

        var reasoning = server.Mode == ModelMode.Reasoning;
        var replan = reasoning && server.Values["advisor_replan_v1"]?.GetValue<bool>() == true;
        var append = replan || reasoning && server.Values["advisor_text_v1"]?.GetValue<bool>() == true;
        var context = new SupervisorContext(_advisor, _search, _memory, _clock, game, goal, append, replan, token,
            SessionReference: reference, AllowReferenceUpdates: allowReferenceUpdates);
        lock (_lock)
        {
            return _supervisor = new SupervisorSession(context, _supervisorSettings!);
        }
    }

    /// <summary>服务端报告的整数字段，不是整数时为 null（只用于界面显示）。</summary>
    private static int? AsInt(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}
