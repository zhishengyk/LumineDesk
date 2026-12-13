using System.IO;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using LumineDesk.App.Composition;
using LumineDesk.App.Localization;
using LumineDesk.App.Overlay;
using LumineDesk.App.Services;
using LumineDesk.Core.Configuration;

namespace LumineDesk.App.ViewModels;

/// <summary>
/// 设置窗口：只放普通用户会改的项（语言、动鼠标时暂停、遮罩、API 密钥、数据文件夹）。
/// 属性直接读写 <see cref="SettingsService.Current"/>，修改后防抖保存；正在运行的会话使用启动时的快照，不受影响。
/// 影响与原版一致性的参数在 <see cref="AdvancedSettingsViewModel"/>。
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IRecipient<OverlayModeChangedMessage>
{
    /// <summary>遮罩背景不透明度下限（百分比）。</summary>
    public const int MinOpacityPercent = 40;

    /// <summary>遮罩背景不透明度上限（百分比）。</summary>
    public const int MaxOpacityPercent = 95;

    /// <summary>设置。</summary>
    private readonly SettingsService _settings;

    /// <summary>翻译。</summary>
    private readonly Translator _translator;

    /// <summary>消息。</summary>
    private readonly IMessenger _messenger;

    /// <summary>打开文件夹。</summary>
    private readonly FolderLauncher _folders;

    /// <summary>程序路径。</summary>
    private readonly AppPaths _paths;

    /// <summary>创建设置窗口的 ViewModel。</summary>
    public SettingsViewModel(SettingsService settings, ConnectStepViewModel connection, Translator translator, IMessenger messenger,
        FolderLauncher folders, AppPaths paths, SupervisorViewModel supervisor)
    {
        _settings = settings;
        _translator = translator;
        _messenger = messenger;
        _folders = folders;
        _paths = paths;
        Connection = connection;
        Supervisor = supervisor;
        Languages = DisplayNames.Languages(translator);
        OverlayModes = DisplayNames.OverlayModes(translator);
        OverlayDocks = DisplayNames.OverlayDocks(translator);
        messenger.Register(this);
    }

    /// <summary>连接设置（API 密钥与主窗口第 1 步共用）。</summary>
    public ConnectStepViewModel Connection { get; }

    /// <summary>可选的任务助手配置与最新状态。</summary>
    public SupervisorViewModel Supervisor { get; }

    /// <summary>界面语言选项（第一项为跟随系统）。</summary>
    public IReadOnlyList<Option<string>> Languages { get; }

    /// <summary>遮罩档位选项。</summary>
    public IReadOnlyList<Option<OverlayMode>> OverlayModes { get; }

    /// <summary>遮罩停靠选项。</summary>
    public IReadOnlyList<Option<OverlayDock>> OverlayDocks { get; }

    /// <summary>当前设置。</summary>
    private AppSettings Current => _settings.Current;

    /// <summary>界面语言代码，空字符串表示跟随系统。修改后立即切换。</summary>
    public string Language
    {
        get => Current.Language ?? string.Empty;
        set
        {
            var code = string.IsNullOrEmpty(value) ? null : value;
            Set(Current.Language, code, v => Current.Language = v);
            _translator.SetLanguage(code);
        }
    }

    /// <summary>我动鼠标时暂停 AI（对应“暂停，空闲后恢复”；关闭为“不影响模拟操作”）。</summary>
    public bool PauseOnMouse
    {
        get => Current.UserTakeover.Mode == UserTakeoverMode.PauseThenResume;
        set => Set(PauseOnMouse, value,
            v => Current.UserTakeover.Mode = v ? UserTakeoverMode.PauseThenResume : UserTakeoverMode.Ignore);
    }

    /// <summary>遮罩默认档位。</summary>
    public OverlayMode OverlayMode
    {
        get => Current.Overlay.Mode;
        set
        {
            if (Set(Current.Overlay.Mode, value, v => Current.Overlay.Mode = v))
            {
                _messenger.Send(new OverlayModeChangedMessage(value));
            }
        }
    }

    /// <summary>遮罩停靠位置。</summary>
    public OverlayDock OverlayDock
    {
        get => Current.Overlay.Dock;
        set => Set(Current.Overlay.Dock, value, v => Current.Overlay.Dock = v);
    }

    /// <summary>遮罩背景不透明度（百分比，40~95），只影响背景，不影响文字。</summary>
    public int OverlayOpacityPercent
    {
        get => (int)Math.Round(Current.Overlay.Opacity * 100);
        set => Set(OverlayOpacityPercent, Math.Clamp(value, MinOpacityPercent, MaxOpacityPercent),
            v => Current.Overlay.Opacity = v / 100.0);
    }

    /// <inheritdoc />
    public void Receive(OverlayModeChangedMessage message) => OnPropertyChanged(nameof(OverlayMode));

    /// <summary>打开执行记录（JSONL）所在的文件夹。</summary>
    [RelayCommand]
    private void OpenRunLogs() => _folders.Open(_paths.Resolve(Current.ExecutionDataDirectory));

    /// <summary>打开程序日志所在的文件夹。</summary>
    [RelayCommand]
    private void OpenAppLogs() => _folders.Open(Path.GetFullPath(_paths.LogDirectory));

    /// <summary>写入设置值并请求保存。</summary>
    /// <returns>值是否变化。</returns>
    private bool Set<T>(T oldValue, T newValue, Action<T> apply, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(oldValue, newValue))
        {
            return false;
        }

        apply(newValue);
        OnPropertyChanged(name);
        _settings.RequestSave();
        return true;
    }
}
