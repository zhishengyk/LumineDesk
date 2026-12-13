using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using LumineDesk.App.Localization;
using LumineDesk.App.Services;
using LumineDesk.Core.Application;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Telemetry;

namespace LumineDesk.App.ViewModels;

/// <summary>主窗口所处的阶段。</summary>
public enum LauncherPhase
{
    /// <summary>三步准备。</summary>
    Setup,

    /// <summary>已点开始，正在启动会话。</summary>
    Starting,

    /// <summary>会话运行中。</summary>
    Running,

    /// <summary>会话已结束，显示总结或错误。</summary>
    Finished,
}

/// <summary>
/// 主窗口：连接模型服务 → 选择游戏窗口 → 开始（设计 6.3、6.4）。
/// 同一时刻只展开当前步骤，已完成的步骤折叠成摘要；运行中换成运行面板，结束后显示总结。
/// 以 10 Hz 拉取遥测快照，热路径不感知界面。
/// </summary>
public sealed partial class LauncherViewModel : ObservableObject, IRecipient<DebugSettingsChangedMessage>
{
    /// <summary>启动进度的各项（对应设计第 9 节的 1~3）。</summary>
    private static readonly string[] ProgressKeys =
        ["launch.progress.server", "launch.progress.reset", "launch.progress.prepare", "launch.progress.switch"];

    /// <summary>会话控制。</summary>
    private readonly SessionController _session;

    /// <summary>遥测汇总。</summary>
    private readonly TelemetryHub _hub;

    /// <summary>时钟。</summary>
    private readonly IClock _clock;

    /// <summary>设置。</summary>
    private readonly SettingsService _settings;

    /// <summary>消息。</summary>
    private readonly IMessenger _messenger;

    /// <summary>桌面操作（会话出错时闪烁任务栏）。</summary>
    private readonly DesktopShell _shell;

    /// <summary>翻译。</summary>
    private readonly Translator _translator;

    /// <summary>用户点了第 1 步的“更改”。</summary>
    private bool _editingConnect;

    /// <summary>用户点了第 2 步的“更改”，或手动改选了窗口：保持第 2 步展开。</summary>
    private bool _editingWindow;

    /// <summary>开始时遥测中的会话信息；出现新的会话信息说明服务检查和上下文重置已完成。</summary>
    private SessionInfo? _sessionAtStart;

    /// <summary>本次启动是否已进入运行（之后的失败算运行中出错，而不是启动失败）。</summary>
    private bool _reachedRunning;

    /// <summary>当前阶段。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSetup), nameof(IsStarting), nameof(IsRunning), nameof(IsFinished), nameof(ShowSteps),
        nameof(StartHint))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private LauncherPhase _phase;

    /// <summary>启动失败的说明，显示在开始按钮上方。</summary>
    [ObservableProperty]
    private FailureInfo? _startFailure;

    /// <summary>运行中出错的说明，显示在结束面板。</summary>
    [ObservableProperty]
    private FailureInfo? _runFailure;

    /// <summary>结束面板的总结（时长、步数、延迟、思考次数）。</summary>
    [ObservableProperty]
    private IReadOnlyList<StatRow> _summary = [];

    /// <summary>调试模式细条的文字，未开启调试时为 null。</summary>
    [ObservableProperty]
    private string? _debugNotice;

    /// <summary>创建主窗口 ViewModel。</summary>
    public LauncherViewModel(ConnectStepViewModel connect, WindowStepViewModel window, RunPanelViewModel runPanel,
        SessionController session, TelemetryHub hub, IClock clock, SettingsService settings, IMessenger messenger, DesktopShell shell,
        Translator translator)
    {
        Connect = connect;
        Window = window;
        RunPanel = runPanel;
        _session = session;
        _hub = hub;
        _clock = clock;
        _settings = settings;
        _messenger = messenger;
        _shell = shell;
        _translator = translator;
        Progress = ProgressKeys.Select(key => new StartProgressItem(key, translator)).ToArray();
        connect.PropertyChanged += OnStepChanged;
        window.PropertyChanged += OnStepChanged;
        connect.Completed += (_, _) =>
        {
            if (connect.IsConnected)
            {
                _editingConnect = false;
            }

            UpdateSteps();
        };
        window.UserSelected += (_, _) =>
        {
            _editingWindow = true;
            UpdateSteps();
        };
        messenger.RegisterAll(this);
        translator.LanguageChanged += (_, _) => OnLanguageChanged();

        // 界面上已不提供 WGC HDR，旧设置中的 WGC HDR 改回 WGC。
        if (settings.Current.Capture.Mode == CaptureMode.WgcHdr)
        {
            settings.Current.Capture.Mode = CaptureMode.Wgc;
            settings.RequestSave();
        }

        UpdateDebugNotice(settings.Current.Debug);
        UpdateSteps();
        _ = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => Poll(),
            Dispatcher.CurrentDispatcher);
    }

    /// <summary>第 1 步。</summary>
    public ConnectStepViewModel Connect { get; }

    /// <summary>第 2 步。</summary>
    public WindowStepViewModel Window { get; }

    /// <summary>运行面板。</summary>
    public RunPanelViewModel RunPanel { get; }

    /// <summary>启动进度。</summary>
    public IReadOnlyList<StartProgressItem> Progress { get; }

    /// <summary>是否在准备阶段。</summary>
    public bool IsSetup => Phase == LauncherPhase.Setup;

    /// <summary>是否正在启动。</summary>
    public bool IsStarting => Phase == LauncherPhase.Starting;

    /// <summary>是否在运行。</summary>
    public bool IsRunning => Phase == LauncherPhase.Running;

    /// <summary>是否已结束。</summary>
    public bool IsFinished => Phase == LauncherPhase.Finished;

    /// <summary>准备和启动阶段显示三步（启动时折叠且不可修改）。</summary>
    public bool ShowSteps => Phase is LauncherPhase.Setup or LauncherPhase.Starting;

    /// <summary>第 1 步是否展开。</summary>
    public bool IsConnectExpanded => IsSetup && (!Connect.IsConnected || _editingConnect);

    /// <summary>第 1 步是否折叠为摘要。</summary>
    public bool IsConnectDone => !IsConnectExpanded && Connect.IsConnected;

    /// <summary>第 2 步是否展开。</summary>
    public bool IsWindowExpanded => IsSetup && Connect.IsConnected && !_editingConnect && (_editingWindow || !Window.IsReady);

    /// <summary>第 2 步是否折叠为摘要。</summary>
    public bool IsWindowDone => !IsWindowExpanded && Connect.IsConnected && Window.IsReady;

    /// <summary>第 2 步是否还没轮到（灰色标题）。</summary>
    public bool IsWindowPending => !IsWindowExpanded && !IsWindowDone;

    /// <summary>开始按钮上方的一行：缺什么，或准备就绪。</summary>
    public string StartHint => Phase switch
    {
        LauncherPhase.Starting => _translator.Get("launch.starting"),
        _ when Connect.IsChecking => _translator.Get("launch.block.checking"),
        _ when !Connect.IsConnected => _translator.Get("launch.block.server"),
        _ => Window.BlockReason ?? _translator.Get("launch.ready"),
    };

    /// <summary>开始按钮上方的提示是否为“缺少条件”（以提醒色显示）。</summary>
    public bool IsStartBlocked => IsSetup && !CanStart();

    /// <inheritdoc />
    public void Receive(DebugSettingsChangedMessage message)
    {
        UpdateDebugNotice(message.Settings);
        UpdateSteps();
    }

    /// <summary>初次自动连接后只触发一次。用户编辑、模拟模式和不明确的目标均保留手动界面。</summary>
    internal bool TryStartChild(ChildLaunchRequest request)
    {
        if (!IsSetup || !Connect.IsConnected || Connect.IsChecking || _editingConnect || _editingWindow ||
            _settings.Current.Debug.MockModelServer || !Window.SelectChild(request) || !CanStart()) return false;
        _ = StartCoreAsync(request);
        return true;
    }

    /// <summary>用户点开始时维持普通选窗流程。</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartAsync() => StartCoreAsync(null);

    /// <summary>手动和自动入口共用同一条启动、停止和错误恢复流程。</summary>
    private async Task StartCoreAsync(ChildLaunchRequest? target)
    {
        if (!Window.TryPrepareStart(target, out var handle, out var game, out var instruction, out var failure))
        {
            StartFailure = failure;
            return;
        }

        StartFailure = null;
        RunFailure = null;
        _editingWindow = false;
        _editingConnect = false;
        _reachedRunning = false;
        _sessionAtStart = _hub.Snapshot().Session;
        foreach (var item in Progress)
        {
            item.State = StartProgressState.Pending;
        }

        Progress[0].State = StartProgressState.Active;
        Phase = LauncherPhase.Starting;
        UpdateSteps();

        SessionOutcome outcome;
        try
        {
            outcome = await _session.RunAsync(game, instruction, handle, target?.AdvisorReference,
                target?.AllowReferenceUpdates == true);
        }
        catch (Exception exception)
        {
            outcome = new SessionOutcome(SessionEnd.Failed, exception, null);
        }

        // 运行时间很短（两次拉取之间就结束）时，按是否已执行过步骤判断是否进入过运行。
        var final = _hub.Snapshot();
        if (final.Session is not null && !ReferenceEquals(final.Session, _sessionAtStart) && final.Counters.Steps > 0)
        {
            _reachedRunning = true;
        }

        OnSessionEnded(outcome);
    }

    /// <summary>前两步完成且不在运行时才能开始。</summary>
    private bool CanStart() => IsSetup && Connect.IsConnected && !Connect.IsChecking && Window.IsReady;

    /// <summary>重新展开第 1 步。</summary>
    [RelayCommand]
    private void EditConnect()
    {
        _editingConnect = true;
        UpdateSteps();
    }

    /// <summary>重新展开第 2 步。</summary>
    [RelayCommand]
    private void EditWindow()
    {
        _editingWindow = true;
        UpdateSteps();
    }

    /// <summary>结束后回到三步界面，前两步保持已完成。</summary>
    [RelayCommand]
    private void StartAgain()
    {
        RunFailure = null;
        Phase = LauncherPhase.Setup;
        UpdateSteps();
    }

    /// <summary>关闭全部调试选项。</summary>
    [RelayCommand]
    private void DisableDebug()
    {
        var debug = _settings.Current.Debug;
        debug.MockModelServer = false;
        debug.SimulateGame = false;
        _settings.RequestSave();
        _messenger.Send(new DebugSettingsChangedMessage(debug));
    }

    /// <summary>会话结束：启动阶段的失败回到准备界面，运行中的结束显示总结或错误。</summary>
    private void OnSessionEnded(SessionOutcome outcome)
    {
        var failure = outcome.End == SessionEnd.Failed
            ? FailureInfo.Describe(_translator, outcome.FailureKind, outcome.Error?.Message)
            : null;
        if (!_reachedRunning)
        {
            if (Progress.FirstOrDefault(item => item.State == StartProgressState.Active) is { } active && failure is not null)
            {
                active.State = StartProgressState.Failed;
            }

            StartFailure = failure;
            Phase = LauncherPhase.Setup;

            // 服务相关的失败说明连接已不可用，回到第 1 步。
            if (failure?.Kind is SessionFailureKind.ServerUnreachable or SessionFailureKind.ServerUnauthorized
                or SessionFailureKind.ServerIncompatible)
            {
                Connect.Invalidate();
            }
        }
        else
        {
            RunFailure = failure;
            Summary = BuildSummary(_hub.Snapshot());
            Phase = LauncherPhase.Finished;
            if (failure is not null)
            {
                _shell.FlashMainWindow();
            }
        }

        UpdateSteps();
    }

    /// <summary>拉取快照：启动中推进进度，运行中更新运行面板。</summary>
    private void Poll()
    {
        if (Phase is not (LauncherPhase.Starting or LauncherPhase.Running))
        {
            return;
        }

        var snapshot = _hub.Snapshot();
        if (Phase == LauncherPhase.Starting)
        {
            UpdateProgress(snapshot);
        }

        if (Phase == LauncherPhase.Running)
        {
            RunPanel.Apply(snapshot, _clock.UnixNow, _clock.Now);
        }
    }

    /// <summary>
    /// 按快照推进启动进度：出现新的会话信息说明服务检查和上下文重置已完成；
    /// 正在切回游戏或等待切回时为最后一项；进入运行后切换到运行面板。
    /// </summary>
    private void UpdateProgress(TelemetrySnapshot snapshot)
    {
        var sessionReady = snapshot.Session is not null && !ReferenceEquals(snapshot.Session, _sessionAtStart);
        var state = snapshot.Status.State;
        var step = !sessionReady ? 0
            : state == AgentState.Starting ? 2
            : state is AgentState.Refocusing or AgentState.FocusLost ? 3
            : state is AgentState.Stopped or AgentState.Failed ? -1
            : 4;
        if (step < 0)
        {
            return;
        }

        for (var index = 0; index < Progress.Count; index++)
        {
            Progress[index].State = index < step ? StartProgressState.Done
                : index == step ? StartProgressState.Active
                : StartProgressState.Pending;
        }

        if (step == 4)
        {
            _reachedRunning = true;
            RunPanel.Apply(snapshot, _clock.UnixNow, _clock.Now);
            Phase = LauncherPhase.Running;
        }
    }

    /// <summary>结束面板的总结。</summary>
    private IReadOnlyList<StatRow> BuildSummary(TelemetrySnapshot snapshot)
    {
        var t = _translator;
        var duration = snapshot.SessionStartedUnix is { } started ? snapshot.StatusSinceUnix - started : 0;
        var latency = snapshot.Metrics.GetValueOrDefault(TelemetryMetric.EndToEnd)?.P50;
        return
        [
            new StatRow(t.Get("summary.duration"), SnapshotText.Duration(duration)),
            new StatRow(t.Get("summary.steps"), snapshot.Counters.Steps.ToString("N0", t.Culture)),
            new StatRow(t.Get("summary.latency"), latency is null ? "—" : $"{SnapshotText.WholeMs(latency)} ms"),
            new StatRow(t.Get("summary.thoughts"), snapshot.Counters.ReasoningRounds.ToString("N0", t.Culture)),
        ];
    }

    /// <summary>两步的状态变化时更新展开状态和开始按钮。</summary>
    private void OnStepChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConnectStepViewModel.State) or nameof(WindowStepViewModel.IsReady)
            or nameof(WindowStepViewModel.BlockReason))
        {
            UpdateSteps();
        }
    }

    /// <summary>通知展开状态、开始提示和按钮可用性；只在展开第 2 步时定时刷新窗口列表。</summary>
    private void UpdateSteps()
    {
        OnPropertyChanged(nameof(IsConnectExpanded));
        OnPropertyChanged(nameof(IsConnectDone));
        OnPropertyChanged(nameof(IsWindowExpanded));
        OnPropertyChanged(nameof(IsWindowDone));
        OnPropertyChanged(nameof(IsWindowPending));
        OnPropertyChanged(nameof(StartHint));
        OnPropertyChanged(nameof(IsStartBlocked));
        StartCommand.NotifyCanExecuteChanged();
        Window.AutoRefresh = IsWindowExpanded;
    }

    /// <summary>根据调试选项生成主窗口顶部的细条。</summary>
    private void UpdateDebugNotice(DebugSettings debug)
    {
        var parts = new List<string>();
        if (debug.MockModelServer)
        {
            parts.Add(_translator.Get("debug.mockServer"));
        }

        if (debug.SimulateGame)
        {
            parts.Add(_translator.Get("debug.simulateGame"));
        }

        var notice = parts.Count == 0
            ? null
            : _translator.Format("debug.notice", string.Join(_translator.Get("common.listSeparator"), parts));
        if (notice is not null && debug.MockModelServer && !debug.SimulateGame)
        {
            notice += _translator.Get("debug.realInput");
        }

        DebugNotice = notice;
    }

    /// <summary>切换语言：重新生成说明文字。</summary>
    private void OnLanguageChanged()
    {
        UpdateDebugNotice(_settings.Current.Debug);
        if (StartFailure is { } start)
        {
            StartFailure = FailureInfo.Describe(_translator, start.Kind, start.Details);
        }

        if (RunFailure is { } run)
        {
            RunFailure = FailureInfo.Describe(_translator, run.Kind, run.Details);
        }

        if (IsFinished)
        {
            Summary = BuildSummary(_hub.Snapshot());
        }

        UpdateSteps();
    }
}
