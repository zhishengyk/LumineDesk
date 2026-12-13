using System.Windows;
using System.Windows.Navigation;
using System.Windows.Threading;
using LumineDesk.App.Services;
using LumineDesk.App.ViewModels;

namespace LumineDesk.App.Views;

/// <summary>设置窗口：语言、动鼠标时暂停、遮罩、API 密钥和数据文件夹；底部链接打开高级参数。</summary>
public partial class SettingsWindow
{
    /// <summary>辅助窗口。</summary>
    private readonly WindowManager _windows;

    /// <summary>创建设置窗口。</summary>
    public SettingsWindow(SettingsViewModel viewModel, WindowManager windows)
    {
        _windows = windows;
        DataContext = viewModel;
        InitializeComponent();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => viewModel.Supervisor.Refresh();
        IsVisibleChanged += (_, _) => timer.IsEnabled = IsVisible;
        Closed += (_, _) => timer.Stop();
    }

    /// <summary>只有用户点击后才交给浏览器打开核实过协议的来源。</summary>
    private void OnOpenSource(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (!e.Uri.IsAbsoluteUri || e.Uri.Scheme is not ("https" or "http") || e.Uri.UserInfo.Length > 0)
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // 没有默认浏览器时仍可在链接提示中查看来源地址。
        }
    }

    /// <summary>打开高级参数（以设置窗口为所有者）。</summary>
    private void OnOpenAdvanced(object sender, RoutedEventArgs e) => _windows.Show<AdvancedSettingsWindow>(this);
}
