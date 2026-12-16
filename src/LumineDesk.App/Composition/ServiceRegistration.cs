using CommunityToolkit.Mvvm.Messaging;
using LumineDesk.App.Localization;
using LumineDesk.App.Logging;
using LumineDesk.App.Overlay;
using LumineDesk.App.Services;
using LumineDesk.App.ViewModels;
using LumineDesk.App.Views;
using LumineDesk.Core.Agent;
using LumineDesk.Core.Application;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Telemetry;
using LumineDesk.Infrastructure.Logging;
using LumineDesk.Infrastructure.Advisor;
using LumineDesk.Infrastructure.ModelServer;
using LumineDesk.Infrastructure.Storage;
using LumineDesk.Platform.Windows;
using LumineDesk.Platform.Windows.Guard;
using LumineDesk.Platform.Windows.Imaging;
using LumineDesk.Platform.Windows.Security;
using LumineDesk.Platform.Windows.Window;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LumineDesk.App.Composition;

/// <summary>
/// 组合根：Port 与实现的对应关系只在这里出现。
/// </summary>
public static class ServiceRegistration
{
    /// <summary>注册全部服务。所有服务都是单例；一次运行期的对象由 <see cref="SessionService"/> 创建并随会话释放。</summary>
    /// <param name="services">服务集合。</param>
    /// <param name="paths">程序路径。</param>
    /// <param name="logBuffer">界面日志缓冲。</param>
    /// <param name="relay">使用固定的本机归档与助手网关配置。</param>
    public static IServiceCollection AddLumineDesk(this IServiceCollection services, AppPaths paths, UiLogBuffer logBuffer,
        bool relay = false)
    {
        services.AddSingleton(paths);
        services.AddSingleton(logBuffer);
        services.AddSingleton<IClock>(SystemClock.Instance);

        // Infrastructure：模型服务、日志、设置与提示词。
        services.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        services.AddSingleton(provider => new SettingsStore(paths.SettingsFile,
            provider.GetRequiredService<ISecretProtector>(), provider.GetRequiredService<ILogger<SettingsStore>>()));
        services.AddSingleton<IPromptRepository>(new PromptRepository(paths.BuiltInPrompts, paths.UserPrompts));
        services.AddSingleton<IModelServerFactory, ModelServerFactory>();
        services.AddSingleton<AdvisorHttp>();
        services.AddSingleton<IGuideImageEncoder, GuideImageEncoder>();
        // 仅当归档启动器显式提供 SSH 配置时启用，默认安装不产生副本或网络请求。
        var supervisor = System.IO.Path.Combine(paths.UserDirectory, "Supervisor");
        var archive = relay ? SshFrameArchive.FromRelayProfile(supervisor)
            : SshFrameArchive.FromLauncher(System.IO.Path.Combine(supervisor, "FrameIndex"));
        if (archive is not null) services.AddSingleton<IFrameArchive>(_ => archive);
        services.AddSingleton(new AdvisorTrace(System.IO.Path.Combine(paths.UserDirectory, "Supervisor", "Tools")));
        services.AddSingleton(new GuideLibrary(System.IO.Path.Combine(paths.UserDirectory, "Supervisor", "Guides")));
        services.AddSingleton(new SkillLibrary(System.IO.Path.Combine(paths.UserDirectory, "Supervisor", "Skills")));
        services.AddSingleton<IAdvisorModel, AdvisorModel>();
        services.AddSingleton<IGuideSearch, GuideSearch>();
        services.AddSingleton<ITaskMemory>(new TaskMemory(System.IO.Path.Combine(paths.UserDirectory, "Supervisor")));
        services.AddSingleton<SupervisorViewModel>();
        services.AddSingleton<IRunLogFactory, RunLogFactory>();

        // Platform：窗口、截图与输入环境、系统指针设置。
        services.AddSingleton<IWindowCatalog, WindowCatalog>();
        services.AddSingleton<IGameEnvironmentFactory, Win32GameEnvironmentFactory>();
        services.AddSingleton(provider => new MousePrecisionGuard(paths.MouseBackupFile,
            provider.GetRequiredService<ILogger<MousePrecisionGuard>>()));
        services.AddSingleton<ISystemMouseSettings>(provider => provider.GetRequiredService<MousePrecisionGuard>());

        // Core：遥测与会话。
        services.AddSingleton<TelemetryHub>();
        services.AddSingleton<IAgentMonitor>(provider => provider.GetRequiredService<TelemetryHub>());
        services.AddSingleton<SessionService>();

        // App：应用服务、ViewModel 与窗口。
        services.AddSingleton<IMessenger>(new StrongReferenceMessenger());
        services.AddSingleton<SettingsService>();
        services.AddSingleton(provider => Translator.LoadBuiltIn(provider.GetRequiredService<SettingsService>().Current.Language));
        services.AddSingleton<SessionController>();
        services.AddSingleton<ProcessSafety>();
        services.AddSingleton<FolderLauncher>();
        services.AddSingleton<DesktopShell>();
        services.AddSingleton<WindowManager>();
        services.AddSingleton<OverlayController>();

        // 主窗口（设计 6.3、6.4）。
        services.AddSingleton<ConnectStepViewModel>();
        services.AddSingleton<WindowStepViewModel>();
        services.AddSingleton<RunPanelViewModel>();
        services.AddSingleton<LauncherViewModel>();
        services.AddSingleton<MainWindow>();

        // 设置、高级参数、提示词、诊断：非模态单例窗口，关闭即隐藏，保留输入与滚动位置。
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<AdvancedSettingsViewModel>();
        services.AddSingleton<PromptsViewModel>();
        services.AddSingleton<DetailsViewModel>();
        services.AddSingleton<PerformanceViewModel>();
        services.AddSingleton<LogViewModel>();
        services.AddSingleton<PromptsPage>();
        services.AddSingleton<RecordsPage>();
        services.AddSingleton<PerformancePage>();
        services.AddSingleton<LogPage>();
        services.AddSingleton<SettingsWindow>();
        services.AddSingleton<AdvancedSettingsWindow>();
        services.AddSingleton<PromptsWindow>();
        services.AddSingleton<DiagnosticsWindow>();
        return services;
    }
}
