using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LumineDesk.App.Localization;
using LumineDesk.App.Services;
using LumineDesk.Core.Agent;
using LumineDesk.Core.Application;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.App.ViewModels;

/// <summary>任务助手设置。网络和存储分别由端口与会话处理。</summary>
public sealed partial class SupervisorViewModel : ObservableObject
{
    /// <summary>本地设置与保存请求。</summary>
    private readonly SettingsService _settings;
    /// <summary>管理正在运行的助手。</summary>
    private readonly SessionService _session;
    /// <summary>视觉连接测试端口。</summary>
    private readonly IAdvisorModel _model;
    /// <summary>文字资源。</summary>
    private readonly Translator _translator;
    /// <summary>编辑配置后，原连接测试结果作废。</summary>
    private int _version;
    /// <summary>连接测试反馈。</summary>
    [ObservableProperty] private string _testResult = "";
    /// <summary>当前阶段、证据和建议。</summary>
    [ObservableProperty] private string _summary = "";
    /// <summary>仅显示实际匹配来源。</summary>
    [ObservableProperty] private GuideSource[] _sources = [];

    /// <summary>绑定设置和本地化资源。</summary>
    public SupervisorViewModel(SettingsService settings, SessionService session, IAdvisorModel model, Translator translator)
    {
        _settings = settings;
        _session = session;
        _model = model;
        _translator = translator;
        translator.LanguageChanged += (_, _) => Refresh();
        Refresh();
    }

    /// <summary>仅在界面线程访问的配置。</summary>
    private SupervisorSettings Current => _settings.Current.Supervisor;

    /// <summary>一个总开关同时启用五项能力。</summary>
    public bool Enabled
    {
        get => Current.Enabled;
        set { if (value != Enabled) { Current.Enabled = value; Changed(nameof(Enabled)); } }
    }

    /// <summary>更换网关时不把旧密钥发给新主机。</summary>
    public string BaseUrl
    {
        get => Current.BaseUrl;
        set
        {
            if (value == BaseUrl) return;
            if (!string.Equals(Current.BaseUrl.TrimEnd('/'), value.TrimEnd('/'), StringComparison.Ordinal))
            {
                Current.ApiKey = null;
                OnPropertyChanged(nameof(ApiKey));
            }

            Current.BaseUrl = value;
            Changed(nameof(BaseUrl), true);
        }
    }

    /// <summary>独立的观察服务凭据。</summary>
    public string ApiKey
    {
        get => Current.ApiKey ?? "";
        set { if (value != ApiKey) { Current.ApiKey = value; Changed(nameof(ApiKey), true); } }
    }

    /// <summary>模型标识。</summary>
    public string Model
    {
        get => Current.Model;
        set { if (value != Model) { Current.Model = value; Changed(nameof(Model), true); } }
    }

    /// <summary>由用户的助手服务解释推理强度，提交后沿用当前助手开关。</summary>
    public string ReasoningEffort
    {
        get => Current.ReasoningEffort ?? "";
        set { if (value != ReasoningEffort) { Current.ReasoningEffort = value; Changed(nameof(ReasoningEffort)); } }
    }

    /// <summary>与实时模型共用网络时，可单独调节助手上传速率。负值按不限速处理。</summary>
    public int UploadKibPerSecond
    {
        get => Math.Max(0, Current.UploadKibPerSecond);
        set
        {
            var rate = Math.Max(0, value);
            if (rate == Current.UploadKibPerSecond) return;
            Current.UploadKibPerSecond = rate;
            Changed(nameof(UploadKibPerSecond));
        }
    }

    /// <summary>随时撤销等待权限，配置变更会终止本次等待。</summary>
    public bool AllowTimedWait
    {
        get => Current.AllowTimedWait;
        set { if (value != AllowTimedWait) { Current.AllowTimedWait = value; Changed(nameof(AllowTimedWait)); } }
    }

    /// <summary>单独授权临时介入。变更时与等待设置一样重建工作者。</summary>
    public bool AllowIntervention
    {
        get => Current.AllowIntervention;
        set { if (value != AllowIntervention) { Current.AllowIntervention = value; Changed(nameof(AllowIntervention)); } }
    }

    /// <summary>复用远端帧归档检索相似地点。</summary>
    public bool SpatialMemory
    {
        get => Current.SpatialMemory;
        set { if (value != SpatialMemory) { Current.SpatialMemory = value; Changed(nameof(SpatialMemory)); } }
    }

    /// <summary>按需查询公开资料。</summary>
    public bool SearchEnabled
    {
        get => Current.SearchEnabled;
        set { if (value != SearchEnabled) { Current.SearchEnabled = value; Changed(nameof(SearchEnabled)); } }
    }

    /// <summary>显式选择检索模式，只有 Auto 支持切换服务。</summary>
    public int Provider
    {
        get => (int)Current.Provider;
        set
        {
            if (value == Provider || !Enum.IsDefined((SearchProvider)value)) return;
            Current.Provider = (SearchProvider)value;
            OnPropertyChanged(nameof(UseCustomSearch));
            OnPropertyChanged(nameof(UseCommunity));
            OnPropertyChanged(nameof(UseUnified));
            Changed(nameof(Provider));
        }
    }

    /// <summary>自定义和联合模式可以使用 JSON 搜索接口。</summary>
    public bool UseCustomSearch => Current.Provider is SearchProvider.Custom or SearchProvider.Unified;

    /// <summary>联合模式可以单独选择网关中的检索模型。</summary>
    public bool UseUnified => Current.Provider == SearchProvider.Unified;

    /// <summary>可选的检索模型和视觉助手共用网关。</summary>
    public string SearchModel
    {
        get => Current.SearchModel;
        set { if (value != SearchModel) { Current.SearchModel = value; Changed(nameof(SearchModel), true); } }
    }

    /// <summary>站内或联合模式均可编辑公开来源。</summary>
    public bool UseCommunity => Current.Provider is SearchProvider.Community or SearchProvider.Unified;

    /// <summary>用户选择的 BWIKI 项目短名。</summary>
    public string WikiProject
    {
        get => Current.WikiProject;
        set { if (value != WikiProject) { Current.WikiProject = value; Changed(nameof(WikiProject), true); } }
    }

    /// <summary>目标社区的游戏编号。</summary>
    public string ForumGameId
    {
        get => Current.ForumGameId;
        set { if (value != ForumGameId) { Current.ForumGameId = value; Changed(nameof(ForumGameId), true); } }
    }

    /// <summary>自选搜索端点。</summary>
    public string SearchUrl
    {
        get => Current.SearchUrl;
        set { if (value != SearchUrl) { Current.SearchUrl = value; Changed(nameof(SearchUrl), true); } }
    }

    /// <summary>应用新设置。运行中编辑地址或凭据需再次开启以避免使用输入中的值。</summary>
    private void Changed(string name, bool connection = false)
    {
        _version++;
        TestResult = "";
        if (connection && _session.IsRunning && Enabled)
        {
            Current.Enabled = false;
            OnPropertyChanged(nameof(Enabled));
        }

        OnPropertyChanged(name);
        _settings.RequestSave();
        _session.ConfigureSupervisor(Current);
        Refresh();
    }

    /// <summary>只提交合成图，不读取实际游戏窗口。忽略旧配置的迟到反馈。</summary>
    [RelayCommand]
    private async Task ProbeAsync(CancellationToken token)
    {
        var version = _version;
        var config = Current.Copy();
        if (!config.Ready)
        {
            TestResult = T("configure");
            return;
        }

        TestResult = T("testing");
        string result;
        try
        {
            result = T(await _model.ProbeAsync(config, token) ? "passed" : "mismatch");
        }
        catch (HttpRequestException ex) when (ex.StatusCode.HasValue)
        {
            result = T("failed") + $" HTTP {(int)ex.StatusCode.Value}";
        }
        catch (Exception)
        {
            result = T("failed");
        }

        if (_version == version)
        {
            TestResult = result;
        }
    }

    /// <summary>读取助手翻译。</summary>
    private string T(string key) => _translator.Get("supervisor." + key);

    /// <summary>设置窗口显示期间轮询，不在推理线程绑定 UI。</summary>
    public void Refresh()
    {
        var snapshot = _session.SupervisorStatus ?? new SupervisorStatus("idle");
        Sources = Enabled ? snapshot.Sources ?? [] : [];
        if (!Enabled || !Current.Ready)
        {
            Summary = Enabled ? T("configure") : T("off");
            return;
        }

        var lines = new List<string> { T(snapshot.Phase) };
        if (snapshot.ObserveOnly) lines.Add(T("observeOnly"));
        if (snapshot.Goal.Length > 0) lines.Add(T("goal") + snapshot.Goal);
        if (snapshot.TrackedTask.Length > 0) lines.Add(T("trackedTask") + snapshot.TrackedTask);
        if (snapshot.AdvisorInControl) lines.Add(T(snapshot.ControlExpired ? "controlExpired" : "inControl"));
        else if (snapshot.WaitRemainingSeconds > 0) lines.Add(T("timeLeft") + Math.Ceiling(snapshot.WaitRemainingSeconds));
        if (snapshot.Objective.Length > 0) lines.Add(T("objective") + snapshot.Objective);
        if (snapshot.Evidence.Length > 0) lines.Add(T("evidence") + snapshot.Evidence);
        if (snapshot.Plan.Length > 0) lines.Add(T("plan") + snapshot.Plan);
        if (snapshot.Hint.Length > 0) lines.Add(T("hint") + snapshot.Hint);
        if (snapshot.ReadCount > 0) lines.Add(T("reads") + snapshot.ReadCount);
        if (snapshot.SearchCount > 0) lines.Add(T("searches") + snapshot.SearchCount);
        if (snapshot.Delivered > 0) lines.Add(T("sent") + snapshot.Delivered);
        if (snapshot.Outcome is "success" or "failed") lines.Add(T("outcome_" + snapshot.Outcome));
        if (snapshot.Search.Length > 0)
        {
            var routes = Sources.Select(source => source.Via).Distinct();
            lines.Add(T(snapshot.Search) + "  " + string.Join(", ", routes));
        }
        if (snapshot.MemoryError) lines.Add(T("memoryError"));
        Summary = string.Join(Environment.NewLine, lines);
    }
}
