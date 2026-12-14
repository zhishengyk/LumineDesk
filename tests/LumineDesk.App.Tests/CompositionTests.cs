using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LumineDesk.App.Composition;
using LumineDesk.App.Localization;
using LumineDesk.App.Logging;
using LumineDesk.App.Overlay;
using LumineDesk.App.Services;
using LumineDesk.App.ViewModels;
using LumineDesk.App.Views;
using LumineDesk.Core.Application;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Prompts;
using LumineDesk.Core.Protocol;
using LumineDesk.Core.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LumineDesk.App.Tests;

/// <summary>
/// 在 STA 线程上加载 App 资源、解析组合根并短暂显示各窗口，检查 XAML、布局和依赖注册；再走一遍主窗口三步、
/// 一次模拟会话、遮罩映射和语言切换。一个进程只能有一个 WPF Application，所以全部放在一个测试里。
/// </summary>
public class CompositionTests
{
    /// <summary>真实服务返回的一条思考（约 130 字），用于检查遮罩对长思考的截断。</summary>
    private const string LatestThought =
        "在晨曦酒庄内，我跟随左侧“沿着水流的方向前行”的任务提示也没什么进展，于是决定先退出任务指引，再去晨曦酒庄外看看能否找到宝箱。"
        + "我准备先转动视角，再按快捷键Z打开“追踪目标”界面，取消当前任务的追踪，然后转动视角寻找晨曦酒庄外可能遗漏的宝箱。";

    /// <summary>较早的一条思考（约 50 字）。</summary>
    private const string OlderThought = "回到大世界后，蓝色的任务指引出现在屏幕右侧。为了查看任务地点，我准备转动视角，朝指引方向观察。";

    /// <summary>组合根、XAML 和 ViewModel。</summary>
    [Fact]
    public void CompositionRootViewsAndViewModels()
    {
        var root = Path.Combine(Path.GetTempPath(), "lumine-app-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.Combine(AppContext.BaseDirectory, "prompts"), Path.Combine(root, "prompts"));
            RunOnSta(() => Exercise(new AppPaths(root)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>测试主体。</summary>
    private static void Exercise(AppPaths paths)
    {
        // 与真实程序一样，异步续体回到界面线程；等待异步操作时用 Await 驱动调度器，而不是阻塞线程。
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var app = new App { StartsHost = false };
        app.InitializeComponent();
        app.ApplyAppearance();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.Null(Application.Current.MainWindow);

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddLumineDesk(paths, new UiLogBuffer());
        services.AddSingleton<IWindowCatalog, UiWindowCatalog>();
        services.AddSingleton<UiModelServerFactory>();
        services.AddSingleton<IModelServerFactory>(provider => provider.GetRequiredService<UiModelServerFactory>());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        // 0. 界面翻译：与 App.OnStartup 相同，在创建窗口前放进应用资源；固定为中文，与系统语言无关。
        var translator = provider.GetRequiredService<Translator>();
        Assert.True(File.Exists(paths.SettingsFile));
        Assert.Equal(new AppSettings().ModelServer.ApiUrl,
            provider.GetRequiredService<Infrastructure.Storage.SettingsStore>().Load().ModelServer.ApiUrl);
        translator.SetLanguage("zh-CN");
        translator.Install(app.Resources);

        // 1. 主窗口和各辅助窗口的 XAML 都能加载。
        var window = provider.GetRequiredService<MainWindow>();
        app.MainWindow = window;
        var launcher = Assert.IsType<LauncherViewModel>(window.DataContext);
        provider.GetRequiredService<ProcessSafety>();
        Assert.IsType<SettingsViewModel>(provider.GetRequiredService<SettingsWindow>().DataContext);
        Assert.IsType<AdvancedSettingsViewModel>(provider.GetRequiredService<AdvancedSettingsWindow>().DataContext);
        provider.GetRequiredService<PromptsWindow>();
        provider.GetRequiredService<DiagnosticsWindow>();

        ExerciseConnectStep(provider, launcher);
        ExerciseWarcraftPrompts(provider.GetRequiredService<IPromptRepository>());
        ExerciseWindowStep(launcher);
        ExerciseMainWindowLayout(provider, window, launcher);
        ExercisePrompts(provider, paths, launcher.Window);
        ExerciseSettings(provider, paths, launcher);
        ExerciseSettingsPersistence(provider, paths, launcher);
        ExerciseSimulatedSession(provider, launcher);
        var overlay = ExerciseOverlay(provider);
        ExerciseDiagnostics(provider);

        // 切换为英文：设置窗口修改语言后立即生效，各处文字换成英文；全程没有缺失的译文。
        var settingsView = provider.GetRequiredService<SettingsViewModel>();
        var settings = provider.GetRequiredService<SettingsService>();
        var selectedGame = launcher.Window.SelectedGame;
        settingsView.Language = "en-US";
        Assert.Equal("en-US", translator.Language);
        Assert.Equal("en-US", settings.Current.Language);
        Assert.Equal("Use system language", settingsView.Languages[0].Label);
        Assert.Equal("Standard", settingsView.OverlayModes.Single(option => option.Value == OverlayMode.Compact).Label);
        Assert.Equal(selectedGame, launcher.Window.SelectedGame);
        Assert.False(string.IsNullOrEmpty(launcher.Window.SelectedGameLabel));
        Assert.Equal("Connect", launcher.Connect.ButtonText);
        Assert.Equal("Check server", launcher.Progress[0].Label);
        Assert.Equal("All", provider.GetRequiredService<DetailsViewModel>().Filters[0].Label);
        var hub = provider.GetRequiredService<TelemetryHub>();
        var clock = provider.GetRequiredService<IClock>();
        hub.OnStatus(new AgentStatus(AgentState.Running));
        overlay.Apply(hub.Snapshot(), new OverlaySettings(), new DebugSettings(), clock.UnixNow, clock.Now, null);
        Assert.StartsWith("Inference", overlay.InferenceText);
        Assert.Empty(translator.MissingKeys);
        settingsView.Language = string.Empty;
        Assert.Null(settings.Current.Language);

        provider.GetRequiredService<WindowManager>().CloseAll();
        window.Close();
        Dispatcher.CurrentDispatcher.InvokeShutdown();
    }

    /// <summary>第 1 步：连接、摘要、作废旧结果、失败说明。</summary>
    private static void ExerciseConnectStep(ServiceProvider provider, LauncherViewModel launcher)
    {
        var connect = launcher.Connect;
        var factory = provider.GetRequiredService<UiModelServerFactory>();

        // 初始：未连接，第 1 步展开，开始按钮不可用并说明原因。
        Assert.Equal(ServerConnectionState.Idle, connect.State);
        Assert.True(launcher.IsConnectExpanded);
        Assert.False(launcher.IsWindowExpanded);
        Assert.False(launcher.StartCommand.CanExecute(null));
        Assert.Equal("先连接模型服务", launcher.StartHint);
        Assert.True(launcher.IsStartBlocked);

        // 地址格式不对时不能连接。
        connect.ApiUrl = "not-a-server";
        Assert.False(connect.HasValidAddress);
        Assert.False(connect.ConnectCommand.CanExecute(null));
        Assert.Contains("地址格式不对", connect.StatusText);

        // 连接成功：摘要包含地址、模式、上下文和往返耗时，第 1 步折叠。
        connect.ApiUrl = "http://localhost:8000";
        Await(connect.ConnectCommand.ExecuteAsync(null));
        Assert.True(connect.IsConnected);
        Assert.StartsWith("localhost:8000 · 思考模式 · 上下文 8K · ", connect.SummaryText);
        Assert.EndsWith(" ms", connect.SummaryText);
        Assert.True(launcher.IsConnectDone);
        Assert.False(launcher.IsConnectExpanded);

        // 密钥变化后作废旧结果。
        Assert.Equal("需要 API 密钥？", connect.ApiKeyLinkText);
        connect.ApiKey = "new-key";
        Assert.False(connect.IsConnected);
        Assert.True(launcher.IsConnectExpanded);
        Assert.Equal("已设置密钥 · 更改", connect.ApiKeyLinkText);

        // 地址在请求途中改变，即使旧请求随后成功，也不能给新地址显示“已连接”。
        var pending = new TaskCompletionSource<ServerConfig>();
        factory.Check = _ => pending.Task;
        var check = connect.ConnectCommand.ExecuteAsync(null);
        Assert.True(connect.IsChecking);
        Assert.Equal("正在连接模型服务…", launcher.StartHint);
        connect.ApiUrl = "http://localhost:8001";
        pending.SetResult(new ServerConfig(ModelMode.Instant, 0, null, null, null, new JsonObject()));
        Await(check);
        Assert.Equal(ServerConnectionState.Idle, connect.State);
        Assert.Null(connect.SummaryText);

        // 失败：按类别给出标题和建议，原始信息放在详细信息里；按钮变为“重试”。
        factory.Check = _ => Task.FromException<ServerConfig>(
            new ModelServerException("Cannot read model server configuration: connection refused", true, "ConnectionError"));
        Await(connect.ConnectCommand.ExecuteAsync(null));
        Assert.True(connect.IsFailed);
        Assert.Equal(SessionFailureKind.ServerUnreachable, connect.Failure!.Kind);
        Assert.Equal("连不上模型服务", connect.Failure.Title);
        Assert.Contains("connection refused", connect.Failure.Details);
        Assert.Equal("重试", connect.ButtonText);
        factory.Check = _ => Task.FromException<ServerConfig>(new ModelServerException("HTTP 401", false, "HTTPError", 401));
        Await(connect.ConnectCommand.ExecuteAsync(null));
        Assert.Equal("服务拒绝访问", connect.Failure!.Title);

        factory.Check = null;
        connect.ApiKey = string.Empty;
        connect.ApiUrl = "http://localhost:8000";
        Await(connect.ConnectCommand.ExecuteAsync(null));
        Assert.True(connect.IsConnected);
        Assert.Null(connect.Failure);
    }

    /// <summary>确认随程序分发的两个魔兽正文能够与两种运行模式组合，并保留新的目标。</summary>
    private static void ExerciseWarcraftPrompts(IPromptRepository prompts)
    {
        foreach (var game in new[] { "world_of_warcraft_cn", "world_of_warcraft_en" })
        {
            var body = prompts.GetGamePrompt(game);
            Assert.Contains("World of Warcraft", body);
            Assert.DoesNotContain("原神", body);
            Assert.DoesNotContain("Genshin", body);
            foreach (var mode in new[] { ModelMode.Instant, ModelMode.Reasoning })
            {
                var template = SystemPromptBuilder.Compose(body, prompts.GetModeEnding(mode, game));
                var prompt = SystemPromptBuilder.Fill(template, "Check the quest log", 15);
                Assert.Contains("Check the quest log", prompt);
                Assert.DoesNotContain("<instruction>", prompt);
                Assert.DoesNotContain("<history_rounds>", prompt);
            }
        }
    }

    /// <summary>第 2 步：窗口列表、游戏匹配、不可用窗口的建议、任务编辑。</summary>
    private static void ExerciseWindowStep(LauncherViewModel launcher)
    {
        var step = launcher.Window;

        // 已知游戏排在前面；其他窗口默认折叠。
        Assert.Equal(4, step.Windows.Count);
        Assert.All(step.Windows, item => Assert.True(item.IsKnownGame));
        Assert.Equal(1, step.OthersCount);
        Assert.Equal("其他窗口（1） ▸", step.OthersText);

        // 用户选择窗口：自动匹配游戏配置，带出默认任务，第 2 步保持展开。
        var genshin = step.Windows.Single(item => item.Info.ProcessName == "YuanShen.exe");
        step.SelectedWindow = genshin;
        Assert.Equal("genshin_impact_cn", step.SelectedGame);
        Assert.Equal("原神 · 中文", step.SelectedGameLabel);
        Assert.Equal("推进游戏主线剧情，逐步探索和解锁地图", step.Instruction);
        Assert.Equal("✓ 1280×720", genshin.CheckText);
        Assert.Equal("原", genshin.Avatar);
        Assert.True(step.IsGameRecognized);
        Assert.True(launcher.IsWindowExpanded);
        Assert.True(launcher.StartCommand.CanExecute(null));
        Assert.Equal("准备就绪", launcher.StartHint);
        Assert.Equal("原神 · 中文 · YuanShen.exe · 推进游戏主线剧情，逐步探索和解锁地图", step.SummaryText);

        // 不可用的窗口也能选中，但给出修复建议并禁用开始。
        step.ToggleOthersCommand.Execute(null);
        Assert.Equal(5, step.Windows.Count);
        Assert.Equal("其他窗口（1） ▾", step.OthersText);
        var other = step.Windows.Single(item => !item.IsUsable);
        Assert.Equal("⚠ 1280×735", other.CheckText);
        Assert.Equal("请在游戏设置中改为 1280×720 或 1920×1080 窗口模式", other.Hint);
        step.SelectedWindow = other;
        Assert.False(step.IsGameRecognized);
        Assert.Equal("genshin_impact_cn", step.SelectedGame);
        Assert.False(launcher.StartCommand.CanExecute(null));
        Assert.Equal("所选窗口暂时不能使用，见列表中的提示", launcher.StartHint);

        // 换回可用窗口；另一款游戏的窗口匹配到对应配置。
        step.SelectedWindow = step.Windows.Single(item => item.Info.ProcessName == "Cyberpunk2077.exe");
        Assert.Equal("cyberpunk_2077_cn", step.SelectedGame);
        Assert.Equal("✓ 1920×1080", step.SelectedWindow!.CheckText);
        Assert.True(launcher.StartCommand.CanExecute(null));
        // 中文界面自动选择中文提示词。手动改成英文后，同游戏的另一种客户端保留该选择。
        step.SelectedWindow = step.Windows.Single(item => item.Info.ProcessName == "Wow.exe");
        Assert.True(step.IsGameRecognized);
        Assert.Equal("world_of_warcraft_cn", step.SelectedGame);
        Assert.Equal("魔兽世界 · 中文", step.SelectedGameLabel);
        Assert.Equal("推进当前追踪的任务，完成目标后交付任务。", step.Instruction);
        step.SelectedGame = "world_of_warcraft_en";
        step.SelectedWindow = step.Windows.Single(item => item.Info.ProcessName == "WowClassic.exe");
        Assert.True(step.IsGameRecognized);
        Assert.Equal("world_of_warcraft_en", step.SelectedGame);
        Assert.Contains("tracked quest", step.Instruction);
        step.SelectedWindow = step.Windows.Single(item => item.Info.ProcessName == "YuanShen.exe");
        Assert.Equal("genshin_impact_cn", step.SelectedGame);
        step.ToggleOthersCommand.Execute(null);
        Assert.Equal(4, step.Windows.Count);

        // 定时刷新不打断当前选择。
        step.RefreshWindows();
        Assert.Equal("YuanShen.exe", step.SelectedWindow!.Info.ProcessName);

        // 任务：清空后恢复默认；修改后可恢复默认。
        step.EditInstructionCommand.Execute(null);
        Assert.True(step.IsEditingInstruction);
        step.Instruction = "  ";
        step.FinishInstructionCommand.Execute(null);
        Assert.False(step.IsEditingInstruction);
        Assert.True(step.IsInstructionDefault);
        step.Instruction = "去蒙德城";
        Assert.False(step.IsInstructionDefault);
        step.RestoreInstructionCommand.Execute(null);
        Assert.True(step.IsInstructionDefault);
    }

    /// <summary>主窗口的实际布局、⋯ 菜单和辅助窗口的生命周期。</summary>
    private static void ExerciseMainWindowLayout(ServiceProvider provider, MainWindow window, LauncherViewModel launcher)
    {
        window.Show();
        var surface = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        Assert.Equal(480, window.Width);
        Assert.Equal(600, window.Height);
        LayoutPreview(surface, 480, 600, "main-window-step.png");
        var start = Assert.IsType<Wpf.Ui.Controls.Button>(window.FindName("StartButton"));
        Assert.True(start.IsEnabled);
        Assert.Equal("开始并切换到游戏", start.Content);
        var list = Assert.IsType<ListBox>(window.FindName("WindowList"));
        Assert.True(list.IsVisible);
        Assert.Same(launcher.Window.SelectedWindow, list.SelectedItem);

        // 最小尺寸下开始按钮仍在窗口内。
        LayoutPreview(surface, 440, 540, "main-window-small.png");
        var startBounds = start.TransformToAncestor(surface).TransformBounds(new Rect(start.RenderSize));
        Assert.InRange(startBounds.Bottom, 1, 540);
        Assert.InRange(startBounds.Right, 1, 440);

        // 第 1 步重新展开后地址输入框可见；连接成功后自动折叠。
        launcher.EditConnectCommand.Execute(null);
        Assert.True(launcher.IsConnectExpanded);
        Assert.False(launcher.IsWindowExpanded);
        Assert.True(((FrameworkElement)window.FindName("ApiUrlBox")).IsVisible);
        Await(launcher.Connect.ConnectCommand.ExecuteAsync(null));
        Assert.True(launcher.IsConnectDone);

        // 第 2 步折叠为摘要，“更改”重新展开。
        launcher.StartAgainCommand.Execute(null);
        Assert.True(launcher.IsWindowExpanded || launcher.IsWindowDone);

        // ⋯ 菜单弹出；辅助窗口关闭只隐藏，再次打开得到同一个窗口。
        var menuButton = Assert.IsType<Wpf.Ui.Controls.Button>(window.FindName("MenuButton"));
        menuButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var menu = Assert.IsType<ContextMenu>(window.FindName("MoreMenu"));
        Assert.True(menu.IsOpen);
        Assert.Equal(6, menu.Items.Count);
        menu.IsOpen = false;

        var windows = provider.GetRequiredService<WindowManager>();
        var settingsWindow = windows.Show<SettingsWindow>(window);
        Assert.Same(window, settingsWindow.Owner);
        LayoutPreview((FrameworkElement)settingsWindow.Content, 440, 560, "settings.png");
        var advanced = windows.Show<AdvancedSettingsWindow>(settingsWindow);
        Assert.Same(settingsWindow, advanced.Owner);
        LayoutPreview((FrameworkElement)advanced.Content, 560, 640, "advanced.png");
        advanced.Close();
        Assert.False(advanced.IsVisible);
        settingsWindow.Close();
        Assert.False(settingsWindow.IsVisible);
        Assert.Same(settingsWindow, windows.Show<SettingsWindow>(window));
        settingsWindow.Close();

        var diagnostics = windows.Show<DiagnosticsWindow>(window);
        diagnostics.ShowRecords();
        LayoutPreview((FrameworkElement)diagnostics.Content, 860, 560, "diagnostics.png");
        diagnostics.Close();
        var prompts = windows.Show<PromptsWindow>(window);
        LayoutPreview((FrameworkElement)prompts.Content, 860, 600, "prompts.png");
        prompts.Close();
        Assert.True(window.IsVisible);
    }

    /// <summary>提示词：修改后不能切换游戏；保存为覆盖；恢复默认；新建游戏通知第 2 步。</summary>
    private static void ExercisePrompts(ServiceProvider provider, AppPaths paths, WindowStepViewModel step)
    {
        var prompts = provider.GetRequiredService<PromptsViewModel>();
        prompts.SelectedGame = "genshin_impact_cn";
        var original = prompts.Text;
        Assert.Contains("推进游戏主线剧情", prompts.PreviewText);
        prompts.Text = original + "\n附加规则";
        Assert.True(prompts.IsDirty);
        Assert.False(prompts.CanSwitchGame);
        prompts.SaveCommand.Execute(null);
        Assert.True(prompts.IsCustomized);
        Assert.True(File.Exists(Path.Combine(paths.UserPrompts, "games", "genshin_impact_cn.txt")));
        prompts.RestoreDefaultCommand.Execute(null);
        Assert.False(prompts.IsCustomized);
        Assert.Equal(original, prompts.Text);

        prompts.NewGameName = "my_game_en";
        prompts.NewGameCommand.Execute(null);
        Assert.Contains("my_game_en", step.Games);
        Assert.Equal("my_game_en", step.SelectedGame);
        Assert.Equal("my_game_en", step.SelectedGameLabel);
        prompts.RestoreDefaultCommand.Execute(null);
        Assert.DoesNotContain("my_game_en", step.Games);
        step.SelectedWindow = step.Windows.Single(item => item.Info.ProcessName == "YuanShen.exe");
        step.SelectedGame = "genshin_impact_cn";
    }

    /// <summary>设置与高级参数：写入当前设置、已修改标记、恢复默认、调试细条、密钥加密保存。</summary>
    private static void ExerciseSettings(ServiceProvider provider, AppPaths paths, LauncherViewModel launcher)
    {
        var settingsView = provider.GetRequiredService<SettingsViewModel>();
        var advanced = provider.GetRequiredService<AdvancedSettingsViewModel>();
        var settings = provider.GetRequiredService<SettingsService>();
        var current = settings.Current;

        // 预设关闭。改变助手地址不得沿用旧密钥，也不影响主模型设置。
        var assistant = settingsView.Supervisor;
        Assert.False(assistant.Enabled);
        Assert.False(assistant.SearchEnabled);
        assistant.BaseUrl = "https://vision.example/v1";
        assistant.ApiKey = "temporary-test";
        assistant.BaseUrl = "https://new.example/v1";
        Assert.Empty(assistant.ApiKey);
        assistant.Enabled = true;
        assistant.SearchEnabled = true;
        Assert.Equal(["Auto", "FreeResearch", "Custom", "Library", "Community", "Unified"], Enum.GetNames<SearchProvider>());
        Assert.Equal((int)SearchProvider.Auto, assistant.Provider);
        assistant.Provider = (int)SearchProvider.FreeResearch;
        Assert.False(assistant.UseCustomSearch);
        assistant.Provider = (int)SearchProvider.Custom;
        Assert.True(assistant.UseCustomSearch);
        assistant.Provider = (int)SearchProvider.Library;
        Assert.False(assistant.UseCustomSearch);
        Assert.Equal(SearchProvider.Library, current.Supervisor.Provider);
        Assert.False(assistant.UseCommunity);
        assistant.Provider = (int)SearchProvider.Community;
        assistant.WikiProject = "demo";
        assistant.ForumGameId = "45";
        Assert.True(assistant.UseCommunity);
        Assert.False(assistant.UseCustomSearch);
        Assert.Equal("demo", current.Supervisor.WikiProject);
        Assert.Equal("45", current.Supervisor.ForumGameId);
        Assert.False(assistant.UseUnified);
        assistant.Provider = (int)SearchProvider.Unified;
        assistant.SearchModel = "alternative-search";
        Assert.True(assistant.UseUnified);
        Assert.True(assistant.UseCommunity);
        Assert.True(assistant.UseCustomSearch);
        Assert.Equal("alternative-search", current.Supervisor.SearchModel);
        Assert.Equal("demo", current.Supervisor.WikiProject);
        Assert.True(current.Supervisor.Enabled);
        assistant.Enabled = false;
        assistant.SearchEnabled = false;

        // 设置：不透明度限制在 40%~95%；“动鼠标时暂停”对应两种接管模式；遮罩档位与运行面板同步。
        settingsView.OverlayOpacityPercent = 20;
        Assert.Equal(0.4, current.Overlay.Opacity, 3);
        settingsView.OverlayOpacityPercent = 72;
        settingsView.PauseOnMouse = false;
        Assert.Equal(UserTakeoverMode.Ignore, current.UserTakeover.Mode);
        settingsView.PauseOnMouse = true;
        Assert.Equal(UserTakeoverMode.PauseThenResume, current.UserTakeover.Mode);
        settingsView.OverlayMode = OverlayMode.Detailed;
        Assert.Equal(OverlayMode.Detailed, launcher.RunPanel.OverlayMode);
        launcher.RunPanel.OverlayMode = OverlayMode.Compact;
        Assert.Equal(OverlayMode.Compact, settingsView.OverlayMode);

        // 高级参数：超出范围的值被限制；已修改标记与计数；单项恢复默认。
        Assert.False(advanced.HasModified);
        Assert.Equal("全部为默认值", advanced.ModifiedText);
        Assert.False(advanced.MockModelServer || advanced.MockReasoning || advanced.SimulateGame);
        Assert.Null(launcher.DebugNotice);
        advanced.MaxExtensionMs = 999;
        Assert.Equal(ContinuitySettings.MaxExtensionLimitMs, current.ActionContinuity.MaxExtensionMs);
        Assert.True(advanced.Modified[nameof(AdvancedSettingsViewModel.MaxExtensionMs)]);
        Assert.Equal("共 1 项已修改", advanced.ModifiedText);
        advanced.ResetCommand.Execute(nameof(AdvancedSettingsViewModel.MaxExtensionMs));
        Assert.Equal(180, current.ActionContinuity.MaxExtensionMs);
        Assert.False(advanced.HasModified);

        // 质量随截图设置保存，可单独还原为原版质量。
        Assert.Equal(95, advanced.JpegQuality);
        advanced.JpegQuality = 72;
        Assert.Equal(72, current.Capture.JpegQuality);
        Assert.True(advanced.Modified[nameof(AdvancedSettingsViewModel.JpegQuality)]);
        advanced.ResetCommand.Execute(nameof(AdvancedSettingsViewModel.JpegQuality));
        Assert.Equal(95, current.Capture.JpegQuality);
        Assert.False(advanced.HasModified);

        // 容量和局数的限制相互独立，支持单独关闭和恢复默认值。
        Assert.Equal(2048, advanced.ExecutionDataMaxMb);
        advanced.ExecutionDataMaxMb = -1;
        Assert.Equal(0, current.ExecutionDataMaxMb);
        Assert.Equal(30, advanced.ExecutionDataMaxRuns);
        Assert.True(advanced.Modified[nameof(AdvancedSettingsViewModel.ExecutionDataMaxMb)]);
        advanced.ResetCommand.Execute(nameof(AdvancedSettingsViewModel.ExecutionDataMaxMb));
        Assert.Equal(2048, current.ExecutionDataMaxMb);
        Assert.False(advanced.HasModified);

        // 无效分辨率不写入；截图方式不提供 WGC HDR。
        advanced.FrameSize = "abc";
        Assert.NotNull(advanced.FrameSizeError);
        Assert.Equal(FrameSize.DefaultSpec, current.Capture.FrameSize);
        Assert.False(advanced.Modified[nameof(AdvancedSettingsViewModel.FrameSize)]);
        advanced.FrameSize = FrameSize.DefaultSpec;
        Assert.Null(advanced.FrameSizeError);
        Assert.Equal(3, advanced.CaptureModes.Count);
        Assert.DoesNotContain(advanced.CaptureModes, option => option.Value == CaptureMode.WgcHdr);
        advanced.CaptureMode = CaptureMode.BitBlt;

        // 模型请求参数变化作废连接结果。
        Assert.True(launcher.Connect.IsConnected);
        advanced.TimeoutSeconds = 30;
        Assert.False(launcher.Connect.IsConnected);
        advanced.ResetAllCommand.Execute(null);
        Assert.Equal(60, current.ModelServer.TimeoutSeconds);
        Assert.Equal(CaptureMode.Wgc, current.Capture.Mode);
        Assert.False(advanced.HasModified);

        // 调试选项：主窗口出现细条，模拟服务自动重新连接；“关闭”一次关掉全部调试选项。
        advanced.MockModelServer = true;
        Assert.Equal("调试模式：模拟服务 · 随机动作会发送到游戏", launcher.DebugNotice);
        WaitFor(() => launcher.Connect.IsConnected, TimeSpan.FromSeconds(5));
        Assert.StartsWith("模拟服务 · ", launcher.Connect.SummaryText);
        advanced.SimulateGame = true;
        Assert.Equal("调试模式：模拟服务 / 模拟游戏", launcher.DebugNotice);
        Assert.True(launcher.Window.Windows[0].IsSimulated);
        launcher.DisableDebugCommand.Execute(null);
        Assert.Null(launcher.DebugNotice);
        Assert.False(advanced.MockModelServer);
        Assert.False(advanced.SimulateGame);
        Assert.False(launcher.Window.Windows[0].IsSimulated);
        Assert.False(launcher.Connect.IsConnected);
        Await(launcher.Connect.ConnectCommand.ExecuteAsync(null));

        // 会话快照是深拷贝；保存后 API 密钥加密，重新读取后还原。
        settingsView.Connection.ApiKey = "secret";
        var snapshot = settings.Snapshot();
        Assert.NotSame(current.ModelServer, snapshot.ModelServer);
        Assert.Equal("secret", snapshot.ModelServer.ApiKey);
        settings.Flush();
        Assert.DoesNotContain("secret", File.ReadAllText(paths.SettingsFile));
        var reloaded = new SettingsService(provider.GetRequiredService<Infrastructure.Storage.SettingsStore>(),
            provider.GetRequiredService<ILogger<SettingsService>>(), paths);
        Assert.Equal("secret", reloaded.Current.ModelServer.ApiKey);
        settingsView.Connection.ApiKey = string.Empty;
        Await(launcher.Connect.ConnectCommand.ExecuteAsync(null));
        Assert.True(launcher.Connect.IsConnected);
    }

    /// <summary>直接修改实际控件，无须先移开焦点或启动会话，也能自动写入本地 JSON 并在重新加载后还原。</summary>
    private static void ExerciseSettingsPersistence(ServiceProvider provider, AppPaths paths, LauncherViewModel launcher)
    {
        var settings = provider.GetRequiredService<SettingsService>();
        var advancedView = provider.GetRequiredService<AdvancedSettingsWindow>();
        var settingsView = provider.GetRequiredService<SettingsWindow>();
        var advanced = provider.GetRequiredService<AdvancedSettingsViewModel>();
        var store = provider.GetRequiredService<Infrastructure.Storage.SettingsStore>();
        var tokens = Descendants(advancedView).OfType<Wpf.Ui.Controls.NumberBox>().Single(control =>
            BindingOperations.GetBindingExpression(control, Wpf.Ui.Controls.NumberBox.ValueProperty)?.ParentBinding.Path.Path
            == nameof(AdvancedSettingsViewModel.MaxTokens));
        var password = Descendants(settingsView).OfType<Wpf.Ui.Controls.PasswordBox>().Single(control =>
            BindingOperations.GetBindingExpression(control, Wpf.Ui.Controls.PasswordBox.PasswordProperty)?.ParentBinding.Path.Path
            == "Connection.ApiKey");
        var originalTokens = advanced.MaxTokens;
        var originalInstruction = launcher.Window.Instruction;

        // 保留绑定并模拟控件自身更新值；此前只调用 ViewModel 的测试覆盖不到尚未失焦的输入。
        tokens.SetCurrentValue(Wpf.Ui.Controls.NumberBox.ValueProperty, 1024.0);
        password.SetCurrentValue(Wpf.Ui.Controls.PasswordBox.PasswordProperty, "persisted-test-key");
        launcher.Window.EditInstructionCommand.Execute(null);
        launcher.Window.Instruction = "保存任务后退出，不启动会话";
        launcher.Window.FinishInstructionCommand.Execute(null);
        Assert.Equal(1024, settings.Current.ModelServer.MaxTokens);
        Assert.Equal("persisted-test-key", settings.Current.ModelServer.ApiKey);

        // 不调用 Flush，等待真实防抖保存，再创建服务模拟重启。
        WaitFor(() => store.Load().ModelServer.MaxTokens == 1024, TimeSpan.FromSeconds(5));
        var reloaded = new SettingsService(store, provider.GetRequiredService<ILogger<SettingsService>>(), paths);
        Assert.Equal("persisted-test-key", reloaded.Current.ModelServer.ApiKey);
        Assert.Equal("保存任务后退出，不启动会话", reloaded.Current.Games[launcher.Window.SelectedGame!].Instruction);
        Assert.DoesNotContain("persisted-test-key", File.ReadAllText(paths.SettingsFile));
        Assert.False(File.ReadAllBytes(paths.SettingsFile).AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));

        // 还原后续会话测试需要的配置。
        advanced.MaxTokens = originalTokens;
        launcher.Connect.ApiKey = string.Empty;
        launcher.Window.Instruction = originalInstruction;
        launcher.Window.FinishInstructionCommand.Execute(null);
        Await(launcher.Connect.ConnectCommand.ExecuteAsync(null));
    }

    /// <summary>模拟服务 + 模拟游戏跑 3 步：启动进度 → 运行面板 → 结束总结。</summary>
    private static void ExerciseSimulatedSession(ServiceProvider provider, LauncherViewModel launcher)
    {
        var advanced = provider.GetRequiredService<AdvancedSettingsViewModel>();
        advanced.MockModelServer = true;
        advanced.SimulateGame = true;
        advanced.MaxSteps = 3;
        var step = launcher.Window;
        WaitFor(() => launcher.Connect.IsConnected, TimeSpan.FromSeconds(5));
        step.SelectedWindow = step.Windows.Single(item => item.IsSimulated);
        Assert.Equal("模拟游戏（无需窗口）", step.SelectedWindow.Title);
        Assert.True(launcher.StartCommand.CanExecute(null));

        var phases = new List<LauncherPhase>();
        launcher.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LauncherViewModel.Phase))
            {
                phases.Add(launcher.Phase);
            }
        };
        var run = launcher.StartCommand.ExecuteAsync(null);
        Assert.True(launcher.IsStarting);
        Assert.False(launcher.StartCommand.CanExecute(null));
        WaitFor(() => run.IsCompleted, TimeSpan.FromSeconds(30), () => string.Join(",", phases));
        run.GetAwaiter().GetResult();

        Assert.Null(launcher.RunFailure?.Details);
        Assert.Equal([LauncherPhase.Starting, LauncherPhase.Running, LauncherPhase.Finished], phases);
        Assert.True(launcher.IsFinished);
        Assert.All(launcher.Progress, item => Assert.Equal(StartProgressState.Done, item.State));
        Assert.Equal(4, launcher.Summary.Count);
        Assert.Equal("3", launcher.Summary[1].Value);
        Assert.NotEqual(SessionEnd.Failed, provider.GetRequiredService<SessionController>().LastOutcome!.End);
        var main = Application.Current.MainWindow!;
        LayoutPreview((FrameworkElement)main.Content, 480, 600, "main-window-finished.png");
        Assert.Single(Application.Current.Windows.OfType<MainWindow>());
        Assert.False(((FrameworkElement)main.FindName("StartButton")).IsVisible);
        Assert.False(((FrameworkElement)main.FindName("WindowList")).IsVisible);

        // 再次开始：回到三步界面，前两步保持已完成。
        launcher.StartAgainCommand.Execute(null);
        Assert.True(launcher.IsSetup);
        Assert.True(launcher.IsConnectDone);
        Assert.True(launcher.IsWindowDone);
        Assert.True(launcher.StartCommand.CanExecute(null));

        advanced.ResetAllCommand.Execute(null);
        Await(launcher.Connect.ConnectCommand.ExecuteAsync(null));
    }

    /// <summary>遮罩：标准档与详细档的映射、错误卡片、总结卡片与空闲隐藏。</summary>
    private static OverlayViewModel ExerciseOverlay(ServiceProvider provider)
    {
        var hub = provider.GetRequiredService<TelemetryHub>();
        var clock = provider.GetRequiredService<IClock>();
        var debug = new DebugSettings { MockModelServer = false, SimulateGame = false };
        hub.OnSessionStarted(new SessionInfo("genshin_impact_cn", "go", ModelMode.Reasoning, "http://x", 32768, 60, 4, 10, null));
        hub.OnStatus(new AgentStatus(AgentState.Starting));
        var overlay = provider.GetRequiredService<OverlayController>().ViewModel;
        var standard = new OverlaySettings { Mode = OverlayMode.Compact, Opacity = 0.5 };
        overlay.Apply(hub.Snapshot(), standard, debug, clock.UnixNow, clock.Now, null);
        Assert.True(overlay.IsStarting);

        hub.OnStatus(new AgentStatus(AgentState.Running));
        hub.OnActionStarted(3,
            [new ActionSlice(10, 0, 0, ["w"]), new ActionSlice(0, -4, 0, ["w", "shift"]), new ActionSlice(0, 0, 0, ["w", "shift", "space"])]);
        foreach (var index in new[] { 0, 1, 2, 3 })
        {
            hub.OnRecord(new JsonObject
            {
                ["observation_index"] = index,
                ["inference_status"] = index == 3 ? "error" : "completed",
                ["action_status"] = index == 3 ? "inference_error" : "executed",
                ["inference_latency_ms"] = 150.0 + index * 100,
                ["observation_captured_at_unix"] = 100.0,
                ["action_started_at_unix"] = 100.15 + index * 0.1,
                ["reasoning_emitted"] = index < 2,
                ["thought"] = index switch { 0 => OlderThought, 1 => LatestThought, _ => string.Empty },
                ["error"] = index == 3 ? "timeout" : null,
            });
        }

        // 标准档：状态、延迟大数字与柱状图、最新思考与较早思考、动作切片。
        overlay.Apply(hub.Snapshot(), standard, debug, clock.UnixNow, clock.Now, null);
        Assert.True(overlay.IsLive);
        Assert.False(overlay.IsDetailed);
        Assert.Equal(OverlayViewModel.StandardWidth, overlay.PanelWidth);
        Assert.Equal("运行中", overlay.StateLabel);
        Assert.Equal("思考模式", overlay.ModeText);
        Assert.Equal(LatestThought, overlay.LatestThought);
        Assert.Equal(OlderThought, Assert.Single(overlay.OlderThoughts).Text);
        Assert.Equal(OverlayViewModel.StandardThoughtLines, overlay.LatestThoughtMaxLines);
        Assert.Equal(3, overlay.LatencyHistory.Count);
        Assert.Equal("350", overlay.LatencyText);
        Assert.Same(HudPalette.Warning, overlay.LatencyBrush);
        Assert.True(overlay.HasAction);
        Assert.Equal(3, overlay.Slices.Count);
        Assert.Equal("W", overlay.Slices[0].Keys);
        Assert.Equal("→", overlay.Slices[0].Arrow);
        Assert.Equal("W\n⇧", overlay.Slices[1].Keys);
        // 超出格子容量的按键省略。
        Assert.Equal("W\n⇧…", overlay.Slices[2].Keys);
        Assert.Equal("+10, −4", overlay.MouseText);
        Assert.Null(overlay.BannerText);
        Assert.Null(overlay.CountersText);
        Assert.True(overlay.ShowHotkeys);
        Assert.Equal(128, ((SolidColorBrush)overlay.Background).Color.A);

        // 详细档：分段条、统计、上下文、计数、强制思考倒计时。
        var detailed = new OverlaySettings { Mode = OverlayMode.Detailed, Opacity = 0.72 };
        overlay.Apply(hub.Snapshot(), detailed, new DebugSettings { MockModelServer = true }, clock.UnixNow, clock.Now, null);
        Assert.True(overlay.IsDetailed);
        Assert.True(overlay.IsDebug);
        Assert.Equal(OverlayViewModel.DetailedWidth, overlay.PanelWidth);
        Assert.Equal(5, overlay.Stages.Count);
        Assert.StartsWith("近 3 步 中位", overlay.StatsText);
        Assert.Contains("已 1 步未思考 · 9 步后强制思考", overlay.ThoughtMeta);
        Assert.StartsWith("重试 0 · 推理出错 1", overlay.CountersText);
        Assert.StartsWith("按住 W + ⇧", overlay.ActionDetail);

        Assert.Equal(OverlayViewModel.DetailedHeight, overlay.PanelHeight);

        var overlayWindow = new OverlayWindow { DataContext = overlay };
        overlayWindow.EnsureHandle();
        Assert.NotEqual(0, overlayWindow.Handle);
        PreviewOverlay(overlayWindow, "overlay-detailed.png");
        overlay.Apply(hub.Snapshot(), standard, debug, clock.UnixNow, clock.Now, null);
        Assert.Equal(OverlayViewModel.StandardHeight, overlay.PanelHeight);
        var live = PreviewOverlay(overlayWindow, "overlay-standard.png");

        // 窗口大小固定：思考增多、出现横幅、切片变化都不改变大小。
        foreach (var index in Enumerable.Range(4, 6))
        {
            hub.OnRecord(new JsonObject
            {
                ["observation_index"] = index,
                ["inference_status"] = "completed",
                ["action_status"] = "executed",
                ["reasoning_emitted"] = true,
                ["thought"] = string.Concat(Enumerable.Repeat(LatestThought, 3)),
            });
        }

        hub.OnStatus(new AgentStatus(AgentState.UserTakeover));
        overlay.Apply(hub.Snapshot(), standard, debug, clock.UnixNow, clock.Now, null);
        Assert.Equal("你在操作鼠标，已暂停 · 停手后自动继续", overlay.BannerText);
        Assert.Equal(0.6, overlay.ContentOpacity);
        Assert.Equal(OverlayViewModel.StandardHeight, overlay.PanelHeight);
        Assert.Equal(live, PreviewOverlay(overlayWindow, "overlay-crowded.png"));

        // 很长的思考按整行截断：不超过行数上限，也不超出剩余空间。
        var clamp = Descendants((DependencyObject)overlayWindow.Content).OfType<LineClamp>().Single();
        Assert.InRange(clamp.VisibleLines, 3, OverlayViewModel.StandardThoughtLines);
        Assert.Equal(clamp.VisibleLines * 18, clamp.ActualHeight, 0.5);
        overlay.LimitHeight(500);
        PreviewOverlay(overlayWindow, "overlay-crowded-small.png");
        Assert.InRange(clamp.VisibleLines, 0, OverlayViewModel.StandardThoughtLines - 1);
        Assert.Equal(clamp.VisibleLines * 18, clamp.ActualHeight, 0.5);

        // 高度不超过客户区的 45%，客户区很小时不低于下限。
        overlay.LimitHeight(500);
        Assert.Equal(OverlayViewModel.MinHeight, overlay.PanelHeight);
        overlay.LimitHeight(720);
        Assert.Equal(324, overlay.PanelHeight);
        overlay.LimitHeight(1080);
        Assert.Equal(OverlayViewModel.StandardHeight, overlay.PanelHeight);

        // 出错结束：错误卡片显示 10 秒后隐藏。
        hub.OnStatus(new AgentStatus(AgentState.Failed, "capture failed"));
        var failed = new SessionOutcome(SessionEnd.Failed, new SessionFailureException(SessionFailureKind.Capture, "stale"), null);
        overlay.Apply(hub.Snapshot(), standard, debug, clock.UnixNow, clock.Now, failed);
        Assert.True(overlay.IsError);
        Assert.Equal("截不到游戏画面", overlay.ErrorTitle);
        // 较小的卡片靠停靠的一角：默认左下。
        Assert.Equal(VerticalAlignment.Bottom, overlay.CardVerticalAlignment);
        Assert.Equal(HorizontalAlignment.Left, overlay.CardHorizontalAlignment);
        overlay.Apply(hub.Snapshot(), new OverlaySettings { Mode = OverlayMode.Compact, Dock = OverlayDock.TopRight }, debug,
            clock.UnixNow, clock.Now, failed);
        Assert.Equal(VerticalAlignment.Top, overlay.CardVerticalAlignment);
        Assert.Equal(HorizontalAlignment.Right, overlay.CardHorizontalAlignment);
        PreviewOverlay(overlayWindow, "overlay-error.png");
        overlay.Apply(hub.Snapshot(), standard, debug, clock.UnixNow + OverlayViewModel.ErrorSeconds + 1, clock.Now, failed);
        Assert.False(overlay.HasCard);

        // 正常结束：总结卡片显示 5 秒。
        hub.OnSessionStarted(new SessionInfo("genshin_impact_cn", "go", ModelMode.Instant, "http://x", null, null, null, 0, null));
        hub.OnStatus(new AgentStatus(AgentState.Stopped));
        overlay.Apply(hub.Snapshot(), standard, debug, clock.UnixNow, clock.Now, null);
        Assert.True(overlay.IsSummary);
        Assert.Equal(4, overlay.Summary.Count);
        overlay.Apply(hub.Snapshot(), standard, debug, clock.UnixNow + OverlayViewModel.SummarySeconds + 1, clock.Now, null);
        Assert.False(overlay.HasCard);
        overlayWindow.Close();
        return overlay;
    }

    /// <summary>诊断窗口的三个页面：性能、日志、运行记录。</summary>
    private static void ExerciseDiagnostics(ServiceProvider provider)
    {
        var hub = provider.GetRequiredService<TelemetryHub>();
        hub.OnSessionStarted(new SessionInfo("genshin_impact_cn", "go", ModelMode.Reasoning, "http://x", 32768, 60, 4, 10, null));
        hub.OnStatus(new AgentStatus(AgentState.Running));
        foreach (var index in new[] { 0, 1, 2 })
        {
            hub.OnRecord(new JsonObject
            {
                ["observation_index"] = index,
                ["inference_status"] = index == 2 ? "error" : "completed",
                ["action_status"] = index == 2 ? "inference_error" : "executed",
                ["inference_latency_ms"] = 150.0 + index * 100,
                ["observation_captured_at_unix"] = 100.0,
                ["action_started_at_unix"] = 100.25 + index * 0.1,
                ["reasoning_emitted"] = index == 1,
                ["thought"] = index == 1 ? "先去传送点" : string.Empty,
                ["error"] = index == 2 ? "timeout" : null,
            });
        }

        var performance = provider.GetRequiredService<PerformanceViewModel>();
        performance.Poll();
        Assert.NotEqual("—", performance.InferenceText);
        Assert.NotEqual("—", performance.Metrics.Single(row => row.Metric == TelemetryMetric.Inference).Last);

        var buffer = provider.GetRequiredService<UiLogBuffer>();
        buffer.Add(DateTime.Now, "INF", "started");
        buffer.Add(DateTime.Now, "WRN", "slow");
        var log = provider.GetRequiredService<LogViewModel>();
        log.Poll();
        Assert.Contains(log.Lines, line => line.Message == "slow");
        log.WarningsOnly = true;
        Assert.All(log.View.Cast<LogLine>(), line => Assert.NotEqual("INF", line.Level));

        var details = provider.GetRequiredService<DetailsViewModel>();
        details.Poll();
        Assert.Equal(3, details.Rows.Count);
        details.Filter = details.Filters.Single(option => option.Value == "error");
        Assert.Single(details.View.Cast<StepRowItem>());
        details.Filter = details.Filters[0];
        details.Search = "传送";
        Assert.Equal(1, Assert.Single(details.View.Cast<StepRowItem>()).Index);
        details.Search = string.Empty;
    }

    /// <summary>驱动调度器直到任务完成（续体需要回到界面线程），然后取结果。</summary>
    private static void Await(Task task)
    {
        WaitFor(() => task.IsCompleted, TimeSpan.FromSeconds(10));
        task.GetAwaiter().GetResult();
    }

    /// <summary>按内容布局遮罩并确认大小等于固定尺寸，可选导出预览；返回运行中卡片的实际大小。</summary>
    private static Size PreviewOverlay(OverlayWindow overlayWindow, string fileName)
    {
        var content = (FrameworkElement)overlayWindow.Content;
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = content.DesiredSize;
        var overlay = (OverlayViewModel)overlayWindow.DataContext;
        Assert.Equal(new Size(overlay.PanelWidth, overlay.PanelHeight), size);
        content.Arrange(new Rect(size));
        content.UpdateLayout();
        SavePreview(content, size.Width, size.Height, fileName);
        var card = ((Panel)content).Children.OfType<Border>().Last();
        return new Size(card.ActualWidth, card.ActualHeight);
    }

    /// <summary>视觉树中的全部后代（深度优先）。</summary>
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }

    /// <summary>让调度器继续处理计时器、绑定和异步续体，直到条件成立；超时明确失败。</summary>
    private static void WaitFor(Func<bool> condition, TimeSpan timeout, Func<string>? details = null)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow + timeout;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            if (condition() || DateTime.UtcNow >= deadline)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Assert.True(condition(), "等待超时 " + details?.Invoke());
    }

    /// <summary>布局后可选导出原生 WPF 渲染，供检查默认尺寸、最小尺寸和展开后的排版。</summary>
    private static void LayoutPreview(FrameworkElement surface, double width, double height, string fileName)
    {
        if (Window.GetWindow(surface) is { IsVisible: true } host)
        {
            host.Width = width;
            host.Height = height;
        }
        else
        {
            surface.Measure(new Size(width, height));
            surface.Arrange(new Rect(0, 0, width, height));
        }

        surface.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        surface.UpdateLayout();
        SavePreview(surface, width, height, fileName);
    }

    /// <summary>设置了 <c>LUMINE_UI_PREVIEW_DIR</c> 时把可视树导出为 PNG。</summary>
    private static void SavePreview(Visual surface, double width, double height, string fileName)
    {
        if (Environment.GetEnvironmentVariable("LUMINE_UI_PREVIEW_DIR") is not { Length: > 0 } directory)
        {
            return;
        }

        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        // 离屏渲染不包含 DWM 的 Mica 底板，先铺主题底色，再绘制原生 WPF 内容。
        var background = new DrawingVisual();
        using (var drawing = background.RenderOpen())
        {
            drawing.DrawRectangle((Brush)Application.Current.Resources["LaunchBackground"], null, new Rect(0, 0, width, height));
        }

        bitmap.Render(background);
        bitmap.Render(surface);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, fileName));
        encoder.Save(stream);
    }

    /// <summary>在 STA 线程上运行。</summary>
    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    /// <summary>复制目录。</summary>
    private static void CopyDirectory(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }
}
