using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using LumineDesk.App.Localization;
using LumineDesk.App.Services;
using LumineDesk.Core.Application;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.App.ViewModels;

/// <summary>
/// 主窗口第 2 步：选择游戏窗口，按进程自动匹配游戏配置，查看和修改任务。
/// 识别出的游戏排在前面，其他窗口默认折叠；展开期间每 2 秒刷新一次列表。
/// </summary>
public sealed partial class WindowStepViewModel : ObservableObject, IRecipient<GamesChangedMessage>,
    IRecipient<DebugSettingsChangedMessage>
{
    /// <summary>定时刷新间隔。</summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    /// <summary>窗口列表。</summary>
    private readonly IWindowCatalog _catalog;

    /// <summary>提示词（游戏列表）。</summary>
    private readonly IPromptRepository _prompts;

    /// <summary>设置。</summary>
    private readonly SettingsService _settings;

    /// <summary>会话控制（没有会话时遮罩跟随这里选中的窗口）。</summary>
    private readonly SessionController _session;

    /// <summary>翻译。</summary>
    private readonly Translator _translator;

    /// <summary>定时刷新。</summary>
    private readonly DispatcherTimer _refreshTimer;

    /// <summary>最近一次枚举的全部窗口（已排序）。</summary>
    private List<WindowItem> _all = [];

    /// <summary>正在由程序修改选择（刷新、自动选中），不视为用户操作。</summary>
    private bool _isProgrammatic;

    /// <summary>选中的窗口。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady), nameof(BlockReason), nameof(SummaryText), nameof(HasSelection))]
    private WindowItem? _selectedWindow;

    /// <summary>是否显示其他窗口。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OthersText))]
    private bool _showOthers;

    /// <summary>选中的游戏配置。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady), nameof(BlockReason), nameof(SelectedGameLabel), nameof(SummaryText))]
    private string? _selectedGame;

    /// <summary>任务指令。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText), nameof(IsInstructionDefault))]
    private string _instruction = string.Empty;

    /// <summary>是否正在编辑任务。</summary>
    [ObservableProperty]
    private bool _isEditingInstruction;

    /// <summary>选中的窗口是否匹配到游戏配置（否则提示选择最接近的配置）。</summary>
    [ObservableProperty]
    private bool _isGameRecognized = true;

    /// <summary>创建第 2 步。</summary>
    public WindowStepViewModel(IWindowCatalog catalog, IPromptRepository prompts, SettingsService settings, SessionController session,
        Translator translator, IMessenger messenger)
    {
        _catalog = catalog;
        _prompts = prompts;
        _settings = settings;
        _session = session;
        _translator = translator;
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = RefreshInterval };
        _refreshTimer.Tick += (_, _) => RefreshWindows();
        messenger.RegisterAll(this);
        translator.LanguageChanged += (_, _) => OnLanguageChanged();
        LoadGames(settings.Current.SelectedGame);
        RefreshWindows();
    }

    /// <summary>用户在列表中改选了窗口。</summary>
    public event EventHandler? UserSelected;

    /// <summary>列表中显示的窗口：识别出的游戏，加上展开时的其他窗口；模拟环境下首项为“模拟游戏”。</summary>
    public ObservableCollection<WindowItem> Windows { get; } = [];

    /// <summary>折叠的其他窗口数量。</summary>
    public int OthersCount => _all.Count(item => !item.IsKnownGame);

    /// <summary>是否有其他窗口。</summary>
    public bool HasOthers => OthersCount > 0;

    /// <summary>“其他窗口（n） ▸ / ▾”。</summary>
    public string OthersText => _translator.Format(ShowOthers ? "window.othersExpanded" : "window.others", OthersCount);

    /// <summary>列表为空时的提示。</summary>
    public bool IsEmpty => Windows.Count == 0;

    /// <summary>游戏配置名。</summary>
    public ObservableCollection<string> Games { get; } = [];

    /// <summary>游戏配置的可读名称选项。</summary>
    public ObservableCollection<Option<string>> GameOptions { get; } = [];

    /// <summary>当前游戏配置的可读名称。</summary>
    public string SelectedGameLabel => GameOptions.FirstOrDefault(option => option.Value == SelectedGame)?.Label ?? string.Empty;

    /// <summary>是否选中了窗口（含模拟占位项）。</summary>
    public bool HasSelection => SelectedWindow is not null;

    /// <summary>任务指令是否与游戏配置的默认值相同。</summary>
    public bool IsInstructionDefault => Instruction.Trim() == DefaultInstruction(SelectedGame);

    /// <summary>是否可以开始：选了游戏配置和可用的窗口；模拟游戏环境下窗口可选。</summary>
    public bool IsReady => SelectedGame is not null && (SimulateGame || SelectedWindow is { IsUsable: true });

    /// <summary>不能开始的原因，可以开始时为 null。</summary>
    public string? BlockReason => SelectedGame is null ? _translator.Get("launch.block.game")
        : SimulateGame ? null
        : SelectedWindow is null ? _translator.Get("launch.block.window")
        : !SelectedWindow.IsUsable ? _translator.Get("launch.block.windowUnusable")
        : null;

    /// <summary>折叠后的摘要：游戏 · 进程 · 任务。</summary>
    public string SummaryText
    {
        get
        {
            var parts = new List<string>();
            if (SelectedGameLabel.Length > 0)
            {
                parts.Add(SelectedGameLabel);
            }

            if (SelectedWindow is { IsSimulated: false } window && window.Info.ProcessName.Length > 0)
            {
                parts.Add(window.Info.ProcessName);
            }
            else if (SelectedWindow is { IsSimulated: true } simulated)
            {
                parts.Add(simulated.Title);
            }

            if (Instruction.Trim().Length > 0)
            {
                parts.Add(Instruction.Trim());
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>是否在展开时定时刷新窗口列表。</summary>
    public bool AutoRefresh
    {
        get => _refreshTimer.IsEnabled;
        set
        {
            if (value == _refreshTimer.IsEnabled)
            {
                return;
            }

            if (value)
            {
                RefreshWindows();
                _refreshTimer.Start();
            }
            else
            {
                _refreshTimer.Stop();
            }

            OnPropertyChanged();
        }
    }

    /// <summary>是否使用模拟游戏环境。</summary>
    private bool SimulateGame => _settings.Current.Debug.SimulateGame;

    /// <inheritdoc />
    public void Receive(GamesChangedMessage message) => LoadGames(message.SelectGame ?? SelectedGame);

    /// <inheritdoc />
    public void Receive(DebugSettingsChangedMessage message)
    {
        RefreshWindows(force: true);
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(BlockReason));
    }

    /// <summary>
    /// 开始前再次检查窗口并记住选择。成功时给出窗口句柄、游戏和任务；失败时给出说明。
    /// </summary>
    /// <param name="handle">游戏窗口；模拟环境下可能为 0。</param>
    /// <param name="game">游戏配置名。</param>
    /// <param name="instruction">任务指令；为空时使用游戏配置中的指令。</param>
    /// <param name="failure">失败说明。</param>
    public bool TryPrepareStart(out nint handle, out string game, out string? instruction, out FailureInfo? failure) =>
        TryPrepareStart(null, out handle, out game, out instruction, out failure);

    /// <summary>自动入口依据进程而非标题或窗口排序定位。无已保存任务时不自动运行。</summary>
    internal bool SelectChild(ChildLaunchRequest request)
    {
        if (SimulateGame || IsEditingInstruction || !Games.Contains(request.Game) ||
            !_settings.Current.Games.TryGetValue(request.Game, out var profile) ||
            string.IsNullOrWhiteSpace(profile.Instruction)) return false;
        RefreshWindows(force: true);
        var handle = request.Match(_all.Select(item => item.Info), profile);
        if (handle == 0 || _all.FirstOrDefault(item => item.Handle == handle) is not { IsUsable: true } window)
            return false;
        SelectedGame = request.Game;
        SelectProgrammatically(window);
        IsGameRecognized = true;
        return Instruction.Trim() == profile.Instruction.Trim();
    }

    /// <summary>启动交接前再次读取窗口，避免复用相同句柄的其他进程接收输入。</summary>
    internal bool TryPrepareStart(ChildLaunchRequest? target, out nint handle, out string game, out string? instruction,
        out FailureInfo? failure)
    {
        handle = 0;
        game = SelectedGame ?? string.Empty;
        instruction = null;
        failure = null;
        if (SelectedGame is null || target is not null && (target.Game != game || SimulateGame))
        {
            return false;
        }

        var settings = _settings.Current;
        if (SimulateGame)
        {
            // 模拟游戏环境：窗口只用于遮罩定位，不校验，也不记作上次的游戏窗口。
            handle = SelectedWindow is { IsSimulated: false } selected && _catalog.Describe(selected.Handle) is not null
                ? selected.Handle
                : 0;
        }
        else
        {
            if (SelectedWindow is not { } window)
            {
                return false;
            }

            // 列表可能已经过时（窗口关闭或改变大小），重新读取。
            var info = _catalog.Describe(window.Handle);
            if (target is not null && (info is null || !settings.Games.TryGetValue(game, out var profile) ||
                target.Match([info], profile) != window.Handle)) return false;
            if (info is null || info.Error is not null)
            {
                failure = FailureInfo.Describe(_translator, SessionFailureKind.WindowInvalid,
                    info?.Error ?? _translator.Get("window.closed"));
                RefreshWindows(force: true);
                return false;
            }

            settings.LastWindow = new WindowMatch { ProcessName = info.ProcessName, ClassName = info.ClassName };
            handle = window.Handle;
        }

        // 记住指令。
        instruction = SaveInstruction();

        IsEditingInstruction = false;
        _settings.RequestSave();
        return true;
    }

    /// <summary>重新枚举窗口，尽量保留当前选择（否则按上次的窗口或游戏的进程名选择）。</summary>
    [RelayCommand]
    private void Refresh() => RefreshWindows(force: true);

    /// <summary>展开或折叠其他窗口。</summary>
    [RelayCommand]
    private void ToggleOthers()
    {
        ShowOthers = !ShowOthers;
        RebuildVisible();
    }

    /// <summary>开始编辑任务。</summary>
    [RelayCommand]
    private void EditInstruction() => IsEditingInstruction = true;

    /// <summary>结束编辑任务；清空时恢复默认。</summary>
    [RelayCommand]
    private void FinishInstruction()
    {
        if (Instruction.Trim().Length == 0)
        {
            Instruction = DefaultInstruction(SelectedGame);
        }

        IsEditingInstruction = false;
        SaveInstruction();
    }

    /// <summary>把非空任务保存到当前游戏配置，无须先启动会话。</summary>
    /// <returns>去除首尾空白后的任务；没有游戏或任务为空时返回 null。</returns>
    private string? SaveInstruction()
    {
        var text = Instruction.Trim();
        if (SelectedGame is not { } game || text.Length == 0)
        {
            return null;
        }

        var settings = _settings.Current;
        if (!settings.Games.TryGetValue(game, out var profile))
        {
            profile = new GameProfileSettings();
            settings.Games[game] = profile;
        }

        if (profile.Instruction != text)
        {
            profile.Instruction = text;
            _settings.RequestSave();
        }

        return text;
    }

    /// <summary>把任务恢复为游戏配置的默认任务。</summary>
    [RelayCommand]
    private void RestoreInstruction()
    {
        Instruction = DefaultInstruction(SelectedGame);
        if (SelectedGame is { } game && _settings.Current.Games.TryGetValue(game, out var profile))
        {
            profile.Instruction = Instruction;
            _settings.RequestSave();
        }
    }

    /// <summary>刷新窗口列表；内容没有变化时不重建，避免定时刷新打断操作。</summary>
    /// <param name="force">即使内容相同也重建（语言或调试选项变化时）。</param>
    public void RefreshWindows(bool force = false)
    {
        var known = KnownProcesses();
        var simulate = SimulateGame;
        var items = _catalog.List()
            .Select(info => new WindowItem(info, _translator, known.Contains(info.ProcessName), simulate))
            .OrderBy(item => item.IsKnownGame ? 0 : 1)
            .ThenBy(item => item.IsUsable ? 0 : 1)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (simulate)
        {
            items.Insert(0, WindowItem.Simulated(_translator));
        }

        if (!force && items.Count == _all.Count && items.Zip(_all).All(pair => pair.First.SameAs(pair.Second)))
        {
            return;
        }

        var previous = SelectedWindow;
        _all = items;
        if (previous is not null && !previous.IsKnownGame && items.Any(item => item.Handle == previous.Handle && !item.IsSimulated))
        {
            ShowOthers = true;
        }

        RebuildVisible();
        var keep = previous is null ? null
            : previous.IsSimulated ? items.FirstOrDefault(item => item.IsSimulated)
            : items.FirstOrDefault(item => item.Handle == previous.Handle && !item.IsSimulated);
        var selected = keep ?? FindPreferredWindow();
        SelectProgrammatically(selected);
        if (selected is not null && selected.Handle != previous?.Handle)
        {
            MatchGameForWindow(selected);
        }

        OnPropertyChanged(nameof(OthersCount));
        OnPropertyChanged(nameof(HasOthers));
        OnPropertyChanged(nameof(OthersText));
    }

    /// <summary>按“显示其他窗口”重建可见列表，保持选择不变。</summary>
    private void RebuildVisible()
    {
        var selected = SelectedWindow;
        _isProgrammatic = true;
        try
        {
            Windows.Clear();
            foreach (var item in _all.Where(item => item.IsKnownGame || ShowOthers))
            {
                Windows.Add(item);
            }
        }
        finally
        {
            _isProgrammatic = false;
        }

        // 列表重建会让 ListBox 暂时清空选择，重新选回同一项（选中的是其他窗口时保持展开）。
        SelectProgrammatically(selected is null ? null : Windows.FirstOrDefault(item => item.SameAs(selected)) ?? selected);
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>由程序设置选择，不触发“用户改选”。</summary>
    private void SelectProgrammatically(WindowItem? item)
    {
        _isProgrammatic = true;
        try
        {
            SelectedWindow = item;
        }
        finally
        {
            _isProgrammatic = false;
        }
    }

    /// <summary>选中的窗口变化：告诉会话控制（遮罩跟随），用户操作时匹配游戏配置。</summary>
    partial void OnSelectedWindowChanged(WindowItem? value)
    {
        _session.SelectedWindow = value is { IsSimulated: false } item ? item.Handle : 0;
        if (_isProgrammatic)
        {
            return;
        }

        if (value is not null)
        {
            MatchGameForWindow(value);
        }

        UserSelected?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>按窗口的进程匹配游戏配置；同一进程优先保留当前配置，其次选择当前界面语言的配置。</summary>
    private void MatchGameForWindow(WindowItem value)
    {
        if (value.IsSimulated)
        {
            IsGameRecognized = true;
            return;
        }

        var candidates = Games.Where(game => _settings.Current.Games.TryGetValue(game, out var profile)
            && profile.MatchesProcess(value.Info.ProcessName)).ToArray();
        var suffix = _translator.Language == "zh-CN" ? "_cn" : "_en";
        var matched = candidates.FirstOrDefault(game => game == SelectedGame)
            ?? candidates.FirstOrDefault(game => game.EndsWith(suffix, StringComparison.Ordinal))
            ?? candidates.FirstOrDefault();
        IsGameRecognized = matched is not null;
        if (matched is not null)
        {
            SelectedGame = matched;
        }
    }

    /// <summary>切换游戏：带出该游戏的指令；还没有可用窗口时按进程名选择。</summary>
    partial void OnSelectedGameChanged(string? value)
    {
        if (value is null)
        {
            return;
        }

        var settings = _settings.Current;
        Instruction = settings.Games.TryGetValue(value, out var profile) && profile.Instruction is { } text
            ? text
            : DefaultInstruction(value);
        if (settings.SelectedGame != value)
        {
            settings.SelectedGame = value;
            _settings.RequestSave();
        }

        if (SelectedWindow is not { IsUsable: true } && FindPreferredWindow() is { } preferred)
        {
            SelectProgrammatically(preferred);
        }
    }

    /// <summary>游戏配置的默认任务：内置配置的原始指令，没有时为全局默认指令。</summary>
    private string DefaultInstruction(string? game) =>
        game is not null && AppSettings.CreateDefaultGames().TryGetValue(game, out var builtIn) && builtIn.Instruction is { } text
            ? text
            : _settings.Current.DefaultInstruction;

    /// <summary>内置评测游戏、所有游戏配置和上次窗口的进程名，用于判断是否为已知游戏。</summary>
    private HashSet<string> KnownProcesses()
    {
        var names = new HashSet<string>(BuiltInGameProcesses.Names, StringComparer.OrdinalIgnoreCase);
        foreach (var profile in _settings.Current.Games.Values)
        {
            if (!string.IsNullOrEmpty(profile.ProcessName))
            {
                names.Add(profile.ProcessName);
            }

            if (profile.ProcessAliases is { } aliases)
            {
                names.UnionWith(aliases.Where(name => !string.IsNullOrWhiteSpace(name)));
            }
        }

        if (_settings.Current.LastWindow?.ProcessName is { Length: > 0 } last)
        {
            names.Add(last);
        }

        return names;
    }

    /// <summary>
    /// 自动选择：上次的窗口或当前游戏的进程，优先可用的；都没有时，若只有一个可用的已知游戏窗口则选它。
    /// 模拟游戏环境下默认选“模拟游戏”。
    /// </summary>
    private WindowItem? FindPreferredWindow()
    {
        if (SimulateGame)
        {
            return _all.FirstOrDefault(item => item.IsSimulated);
        }

        var settings = _settings.Current;
        var profile = SelectedGame is null ? null : settings.Games.GetValueOrDefault(SelectedGame);
        bool IsLastWindow(WindowItem item) =>
            settings.LastWindow?.ProcessName is { Length: > 0 } name
            && string.Equals(item.Info.ProcessName, name, StringComparison.OrdinalIgnoreCase);

        var preferred = _all.Where(item => IsLastWindow(item) || profile?.MatchesProcess(item.Info.ProcessName) == true)
            .OrderBy(item => item.IsUsable ? 0 : 1)
            .ThenBy(item => IsLastWindow(item) ? 0 : 1)
            .FirstOrDefault();
        if (preferred is not null)
        {
            return preferred;
        }

        var usableGames = _all.Where(item => item.IsKnownGame && item.IsUsable).Take(2).ToArray();
        return usableGames.Length == 1 ? usableGames[0] : null;
    }

    /// <summary>重新载入游戏列表。</summary>
    private void LoadGames(string? select)
    {
        Games.Clear();
        foreach (var game in _prompts.ListGames())
        {
            Games.Add(game);
        }

        RebuildGameOptions();
        SelectedGame = select is not null && Games.Contains(select) ? select : Games.FirstOrDefault();
        RefreshWindows(force: true);
    }

    /// <summary>为内置游戏生成可读名称，自定义游戏保留自己的名称；只增删变化的选项。</summary>
    private void RebuildGameOptions()
    {
        foreach (var stale in GameOptions.Where(option => !Games.Contains(option.Value)).ToArray())
        {
            GameOptions.Remove(stale);
        }

        foreach (var game in Games)
        {
            if (GameOptions.Any(option => option.Value == game))
            {
                continue;
            }

            var key = "games." + game;
            GameOptions.Add(_translator.Languages.Any(pack => pack.Strings.ContainsKey(key))
                ? new Option<string>(game, key, _translator)
                : new Option<string>(game, game));
        }

        OnPropertyChanged(nameof(SelectedGameLabel));
    }

    /// <summary>切换语言：重建列表文字和摘要。</summary>
    private void OnLanguageChanged()
    {
        RefreshWindows(force: true);
        OnPropertyChanged(nameof(SelectedGameLabel));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(BlockReason));
        OnPropertyChanged(nameof(OthersText));
    }
}
