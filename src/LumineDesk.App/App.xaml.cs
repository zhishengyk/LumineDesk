using System.IO;
using System.Windows;
using System.Windows.Threading;
using LumineDesk.App.Composition;
using LumineDesk.App.Localization;
using LumineDesk.App.Logging;
using LumineDesk.App.Overlay;
using LumineDesk.App.Services;
using LumineDesk.App.ViewModels;
using LumineDesk.App.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Wpf.Ui.Appearance;

namespace LumineDesk.App;

/// <summary>
/// 程序入口：单实例检查、日志、组合根、兜底还原，然后显示主窗口。
/// </summary>
public partial class App
{
    /// <summary>单实例互斥量名称：两个实例会争用 ClipCursor 和指针设置备份。</summary>
    private const string InstanceMutexName = "LumineDesk.SingleInstance";

    /// <summary>退出时等待会话收尾的最长时间。</summary>
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    /// <summary>单实例互斥量。</summary>
    private Mutex? _instanceMutex;

    /// <summary>宿主。</summary>
    private IHost? _host;

    /// <summary>
    /// 是否在 Startup 时创建宿主并显示主窗口。界面测试只需要应用资源，设为 false：
    /// WPF 在第一次处理调度队列时就会触发 Startup，即使没有调用 Run。
    /// </summary>
    public bool StartsHost { get; init; } = true;

    /// <summary>启动。</summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!StartsHost)
        {
            return;
        }

        ApplyAppearance();
        _instanceMutex = new Mutex(true, InstanceMutexName, out var created);
        if (!created)
        {
            // 此时还没有读取设置，按系统语言提示。
            MessageBox.Show(Translator.LoadBuiltIn(null).Get("app.alreadyRunning"), "LumineDesk", MessageBoxButton.OK,
                MessageBoxImage.Information);
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }

        // 1. 日志：文件 + 界面缓冲。
        var paths = new AppPaths(AppContext.BaseDirectory);
        Directory.CreateDirectory(paths.UserDirectory);
        var logBuffer = new UiLogBuffer();
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(paths.LogDirectory, "lumine-.log"), rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .WriteTo.Sink(new UiLogSink(logBuffer))
            .CreateLogger();

        // 2. 组合根。
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ContentRootPath = paths.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddSerilog(Log.Logger, dispose: true);
        var relay = e.Args is ["--archive-relay", ..];
        try
        {
            builder.Services.AddLumineDesk(paths, logBuffer, relay);
        }
        catch (Exception error) when (relay && error is IOException or InvalidDataException or
                                       System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Log.Error("Frame relay profile unavailable ({Reason})", error.GetType().Name);
            MessageBox.Show("无法读取助手归档配置 User/Supervisor/FrameRelay.json。请检查配置及 SSH 路径。",
                "LumineDesk", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }
        _host = builder.Build();
        if (relay) Log.Information("Advisor frame relay profile loaded");

        // 界面翻译放进应用资源，XAML 中的 {l:Tr ...} 由此取译文；必须在创建任何窗口之前。
        _host.Services.GetRequiredService<Translator>().Install(Resources);

        // 3. 兜底还原，界面线程异常只记录不退出。
        _host.Services.GetRequiredService<ProcessSafety>().Install();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        _host.Services.GetRequiredService<SessionController>();
        _host.Services.GetRequiredService<ILogger<App>>().LogInformation("LumineDesk started from {Directory}", paths.BaseDirectory);

        _host.Services.GetRequiredService<OverlayController>().Start();

        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();

        // 保存的地址非空时在后台连接一次；成功则第 1 步直接显示为已完成。
        _ = ConnectAndStartAsync(_host.Services.GetRequiredService<LauncherViewModel>(), relay ? e.Args[1..] : e.Args);
    }

    /// <summary>只在本次启动的初始连接成功后尝试自动运行。重连和手动停止不会重新触发。</summary>
    private async Task ConnectAndStartAsync(LauncherViewModel launcher, string[] arguments)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var target = ChildLaunchRequest.Parse(arguments, process.SessionId, SystemParameters.IsRemoteSession);
            var selection = launcher.Window.SelectedGame;
            var instruction = launcher.Window.Instruction;
            await launcher.Connect.AutoConnectAsync();
            if (target is null || Dispatcher.HasShutdownStarted || MainWindow is not { IsVisible: true }) return;
            if (selection != launcher.Window.SelectedGame || instruction != launcher.Window.Instruction ||
                !launcher.TryStartChild(target))
            {
                Log.Information("Automatic start declined. Check the selected session, process and profile.");
            }
        }
        catch (Exception error)
        {
            Log.Warning(error, "Initial connection or child launch failed");
        }
    }

    /// <summary>统一 Fluent 深色主题并使用 Windows 系统强调色。</summary>
    public void ApplyAppearance()
    {
        ApplicationThemeManager.Apply(ApplicationTheme.Dark);
        ApplicationAccentColorManager.ApplySystemAccent();
    }

    /// <summary>退出：停止会话并等待收尾、保存设置、兜底还原。</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            var services = _host.Services;
            services.GetRequiredService<SessionController>().StopAndWait(ShutdownTimeout);
            services.GetRequiredService<SettingsService>().Flush();
            services.GetRequiredService<ProcessSafety>().Restore();
            _host.Dispose();
        }

        Log.CloseAndFlush();
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>界面线程未处理的异常：记录并提示，不退出程序。</summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _host?.Services.GetRequiredService<ILogger<App>>().LogError(e.Exception, "UI exception: {Message}", e.Exception.Message);
        MessageBox.Show(e.Exception.Message, "LumineDesk", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
