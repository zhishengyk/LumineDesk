using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using LumineDesk.App.Localization;
using LumineDesk.App.Services;
using LumineDesk.Core.Configuration;

namespace LumineDesk.App.ViewModels;

/// <summary>
/// 高级参数窗口：影响与原版一致性的参数和开发者选项（设计 6.5）。
/// 每项与默认值比较，标出已修改的项，可单项或全部恢复默认。
/// </summary>
public sealed partial class AdvancedSettingsViewModel : ObservableObject, IRecipient<DebugSettingsChangedMessage>
{
    /// <summary>默认值（新建的设置对象）。</summary>
    private static readonly AppSettings Defaults = new();

    /// <summary>设置。</summary>
    private readonly SettingsService _settings;

    /// <summary>消息（调试选项、连接参数变化时通知主窗口）。</summary>
    private readonly IMessenger _messenger;

    /// <summary>翻译。</summary>
    private readonly Translator _translator;

    /// <summary>界面中的分辨率文本（可能无效）。</summary>
    private string _frameSize;

    /// <summary>分辨率输入的错误。</summary>
    [ObservableProperty]
    private string? _frameSizeError;

    /// <summary>创建高级参数 ViewModel。</summary>
    public AdvancedSettingsViewModel(SettingsService settings, Translator translator, IMessenger messenger)
    {
        _settings = settings;
        _messenger = messenger;
        _translator = translator;
        translator.LanguageChanged += (_, _) => OnPropertyChanged(nameof(ModifiedText));
        _frameSize = settings.Current.Capture.FrameSize;
        CaptureModes = DisplayNames.CaptureModes(translator);
        ContinuityModes = DisplayNames.ContinuityModes(translator);
        Modified = new ModifiedFlags(IsModified);
        messenger.Register(this);
    }

    /// <summary>截图方式选项（不含 WGC HDR）。</summary>
    public IReadOnlyList<Option<CaptureMode>> CaptureModes { get; }

    /// <summary>动作衔接选项。</summary>
    public IReadOnlyList<Option<ContinuityMode>> ContinuityModes { get; }

    /// <summary>按属性名索引的“已修改”标记。</summary>
    public ModifiedFlags Modified { get; }

    /// <summary>与默认值不同的项数。</summary>
    public int ModifiedCount => ResettableNames.Count(IsModified);

    /// <summary>是否有已修改的项。</summary>
    public bool HasModified => ModifiedCount > 0;

    /// <summary>底部的“共 n 项已修改 / 全部为默认值”。</summary>
    public string ModifiedText => HasModified
        ? _translator.Format("advanced.modifiedCount", ModifiedCount)
        : _translator.Get("advanced.allDefault");

    /// <summary>当前设置。</summary>
    private AppSettings Current => _settings.Current;

    /// <summary>可以恢复默认的属性名。</summary>
    private static readonly string[] ResettableNames =
    [
        nameof(ModelName), nameof(MaxTokens), nameof(TimeoutSeconds), nameof(CaptureMode), nameof(FrameSize), nameof(JpegQuality),
        nameof(ContinuityMode), nameof(MaxExtensionMs), nameof(VisualFeedback), nameof(TakeoverPauseMs), nameof(MaxSteps),
        nameof(ExecutionDataDirectory), nameof(ExecutionDataMaxRuns), nameof(ExecutionDataMaxMb),
        nameof(MockModelServer), nameof(MockReasoning), nameof(SimulateGame),
    ];

    /// <summary>模型名（请求中的 model 字段）。</summary>
    public string ModelName
    {
        get => Current.ModelServer.ModelName;
        set => Set(Current.ModelServer.ModelName, value.Trim(), v => Current.ModelServer.ModelName = v);
    }

    /// <summary>最大生成长度（max_tokens）。</summary>
    public int MaxTokens
    {
        get => Current.ModelServer.MaxTokens;
        set => Set(Current.ModelServer.MaxTokens, Math.Max(1, value), v => Current.ModelServer.MaxTokens = v);
    }

    /// <summary>请求超时（秒）。</summary>
    public double TimeoutSeconds
    {
        get => Current.ModelServer.TimeoutSeconds;
        set => Set(Current.ModelServer.TimeoutSeconds, Math.Max(1, value), v => Current.ModelServer.TimeoutSeconds = v);
    }

    /// <summary>截图方式。</summary>
    public CaptureMode CaptureMode
    {
        get => Current.Capture.Mode;
        set => Set(Current.Capture.Mode, value, v => Current.Capture.Mode = v);
    }

    /// <summary>发送画面的 JPEG 质量，设置在下次启动会话时生效。</summary>
    public int JpegQuality
    {
        get => Current.Capture.JpegQuality;
        set => Set(Current.Capture.JpegQuality, Math.Clamp(value, 1, 100), v => Current.Capture.JpegQuality = v);
    }

    /// <summary>发送画面尺寸（frame_size），如 1280x720；无效时不写入设置。</summary>
    public string FrameSize
    {
        get => _frameSize;
        set
        {
            if (!SetProperty(ref _frameSize, value))
            {
                return;
            }

            try
            {
                Core.Configuration.FrameSize.Parse(value);
                FrameSizeError = null;
                Current.Capture.FrameSize = value.Trim();
                Changed(nameof(FrameSize));
            }
            catch (Exception exception)
            {
                FrameSizeError = exception.Message;
            }
        }
    }

    /// <summary>动作衔接（action_continuity）。</summary>
    public ContinuityMode ContinuityMode
    {
        get => Current.ActionContinuity.Mode;
        set => Set(Current.ActionContinuity.Mode, value, v => Current.ActionContinuity = Current.ActionContinuity with { Mode = v });
    }

    /// <summary>动作衔接的最长延长（max_extension_ms，0~250）。</summary>
    public int MaxExtensionMs
    {
        get => Current.ActionContinuity.MaxExtensionMs;
        set => Set(Current.ActionContinuity.MaxExtensionMs, Math.Clamp(value, 0, ContinuitySettings.MaxExtensionLimitMs),
            v => Current.ActionContinuity = Current.ActionContinuity with { MaxExtensionMs = v });
    }

    /// <summary>动作衔接是否参考画面变化。</summary>
    public bool VisualFeedback
    {
        get => Current.ActionContinuity.VisualFeedback;
        set => Set(Current.ActionContinuity.VisualFeedback, value,
            v => Current.ActionContinuity = Current.ActionContinuity with { VisualFeedback = v });
    }

    /// <summary>停手后恢复前的等待（user_mouse_pause_ms）。</summary>
    public int TakeoverPauseMs
    {
        get => Current.UserTakeover.PauseMs;
        set => Set(Current.UserTakeover.PauseMs, Math.Clamp(value, 0, 60_000), v => Current.UserTakeover.PauseMs = v);
    }

    /// <summary>最大步数（max_steps），0 表示不限。</summary>
    public int MaxSteps
    {
        get => Current.MaxSteps;
        set => Set(Current.MaxSteps, Math.Max(0, value), v => Current.MaxSteps = v);
    }

    /// <summary>执行记录目录（相对路径以程序目录为根）。</summary>
    public string ExecutionDataDirectory
    {
        get => Current.ExecutionDataDirectory;
        set => Set(Current.ExecutionDataDirectory, value.Trim(), v => Current.ExecutionDataDirectory = v);
    }

    /// <summary>保留的执行记录数（按运行计），0 关闭次数限制。</summary>
    public int ExecutionDataMaxRuns
    {
        get => Current.ExecutionDataMaxRuns;
        set => Set(Current.ExecutionDataMaxRuns, Math.Max(0, value), v => Current.ExecutionDataMaxRuns = v);
    }

    /// <summary>本地执行记录总容量（MiB），0 关闭容量限制。</summary>
    public int ExecutionDataMaxMb
    {
        get => Current.ExecutionDataMaxMb;
        set => Set(Current.ExecutionDataMaxMb, Math.Max(0, value), v => Current.ExecutionDataMaxMb = v);
    }

    /// <summary>使用模拟模型服务。</summary>
    public bool MockModelServer
    {
        get => Current.Debug.MockModelServer;
        set => Set(Current.Debug.MockModelServer, value, v => Current.Debug.MockModelServer = v);
    }

    /// <summary>模拟服务输出思考（reasoning 模式，否则 instant 模式）。</summary>
    public bool MockReasoning
    {
        get => Current.Debug.MockReasoning;
        set => Set(Current.Debug.MockReasoning, value, v => Current.Debug.MockReasoning = v);
    }

    /// <summary>使用模拟游戏环境。</summary>
    public bool SimulateGame
    {
        get => Current.Debug.SimulateGame;
        set => Set(Current.Debug.SimulateGame, value, v => Current.Debug.SimulateGame = v);
    }

    /// <inheritdoc />
    public void Receive(DebugSettingsChangedMessage message)
    {
        OnPropertyChanged(nameof(MockModelServer));
        OnPropertyChanged(nameof(MockReasoning));
        OnPropertyChanged(nameof(SimulateGame));
        RefreshModified();
    }

    /// <summary>把一项恢复默认。</summary>
    /// <param name="name">属性名。</param>
    [RelayCommand]
    private void Reset(string? name)
    {
        switch (name)
        {
            case nameof(ModelName): ModelName = Defaults.ModelServer.ModelName; break;
            case nameof(MaxTokens): MaxTokens = Defaults.ModelServer.MaxTokens; break;
            case nameof(TimeoutSeconds): TimeoutSeconds = Defaults.ModelServer.TimeoutSeconds; break;
            case nameof(CaptureMode): CaptureMode = Defaults.Capture.Mode; break;
            case nameof(FrameSize): FrameSize = Defaults.Capture.FrameSize; break;
            case nameof(JpegQuality): JpegQuality = Defaults.Capture.JpegQuality; break;
            case nameof(ContinuityMode): ContinuityMode = Defaults.ActionContinuity.Mode; break;
            case nameof(MaxExtensionMs): MaxExtensionMs = Defaults.ActionContinuity.MaxExtensionMs; break;
            case nameof(VisualFeedback): VisualFeedback = Defaults.ActionContinuity.VisualFeedback; break;
            case nameof(TakeoverPauseMs): TakeoverPauseMs = Defaults.UserTakeover.PauseMs; break;
            case nameof(MaxSteps): MaxSteps = Defaults.MaxSteps; break;
            case nameof(ExecutionDataDirectory): ExecutionDataDirectory = Defaults.ExecutionDataDirectory; break;
            case nameof(ExecutionDataMaxRuns): ExecutionDataMaxRuns = Defaults.ExecutionDataMaxRuns; break;
            case nameof(ExecutionDataMaxMb): ExecutionDataMaxMb = Defaults.ExecutionDataMaxMb; break;
            case nameof(MockModelServer): MockModelServer = Defaults.Debug.MockModelServer; break;
            case nameof(MockReasoning): MockReasoning = Defaults.Debug.MockReasoning; break;
            case nameof(SimulateGame): SimulateGame = Defaults.Debug.SimulateGame; break;
        }
    }

    /// <summary>全部恢复默认。</summary>
    [RelayCommand]
    private void ResetAll()
    {
        foreach (var name in ResettableNames)
        {
            Reset(name);
        }
    }

    /// <summary>指定项是否与默认值不同。</summary>
    private bool IsModified(string name) => name switch
    {
        nameof(ModelName) => ModelName != Defaults.ModelServer.ModelName,
        nameof(MaxTokens) => MaxTokens != Defaults.ModelServer.MaxTokens,
        nameof(TimeoutSeconds) => !TimeoutSeconds.Equals(Defaults.ModelServer.TimeoutSeconds),
        nameof(CaptureMode) => CaptureMode != Defaults.Capture.Mode,
        nameof(FrameSize) => Current.Capture.FrameSize != Defaults.Capture.FrameSize,
        nameof(JpegQuality) => JpegQuality != Defaults.Capture.JpegQuality,
        nameof(ContinuityMode) => ContinuityMode != Defaults.ActionContinuity.Mode,
        nameof(MaxExtensionMs) => MaxExtensionMs != Defaults.ActionContinuity.MaxExtensionMs,
        nameof(VisualFeedback) => VisualFeedback != Defaults.ActionContinuity.VisualFeedback,
        nameof(TakeoverPauseMs) => TakeoverPauseMs != Defaults.UserTakeover.PauseMs,
        nameof(MaxSteps) => MaxSteps != Defaults.MaxSteps,
        nameof(ExecutionDataDirectory) => ExecutionDataDirectory != Defaults.ExecutionDataDirectory,
        nameof(ExecutionDataMaxRuns) => ExecutionDataMaxRuns != Defaults.ExecutionDataMaxRuns,
        nameof(ExecutionDataMaxMb) => ExecutionDataMaxMb != Defaults.ExecutionDataMaxMb,
        nameof(MockModelServer) => MockModelServer != Defaults.Debug.MockModelServer,
        nameof(MockReasoning) => MockReasoning != Defaults.Debug.MockReasoning,
        nameof(SimulateGame) => SimulateGame != Defaults.Debug.SimulateGame,
        _ => false,
    };

    /// <summary>写入设置值并请求保存。</summary>
    private void Set<T>(T oldValue, T newValue, Action<T> apply, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(oldValue, newValue))
        {
            return;
        }

        apply(newValue);
        OnPropertyChanged(name);
        Changed(name);
    }

    /// <summary>保存，更新“已修改”标记，并按需要通知主窗口（连接参数、调试选项）。</summary>
    private void Changed(string? name)
    {
        _settings.RequestSave();
        RefreshModified();
        if (name is nameof(ModelName) or nameof(TimeoutSeconds))
        {
            _messenger.Send(new ConnectionSettingsChangedMessage());
        }

        if (name is nameof(MockModelServer) or nameof(MockReasoning) or nameof(SimulateGame))
        {
            _messenger.Send(new DebugSettingsChangedMessage(Current.Debug));
        }
    }

    /// <summary>更新“已修改”标记与计数。</summary>
    private void RefreshModified()
    {
        Modified.Refresh();
        OnPropertyChanged(nameof(ModifiedCount));
        OnPropertyChanged(nameof(HasModified));
        OnPropertyChanged(nameof(ModifiedText));
    }
}
