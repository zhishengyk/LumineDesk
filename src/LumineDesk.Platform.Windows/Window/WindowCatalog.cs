using System.Diagnostics;
using System.Runtime.InteropServices;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Platform.Windows.Native;

namespace LumineDesk.Platform.Windows.Window;

/// <summary>
/// 枚举可见、有标题的顶层窗口。
/// </summary>
public sealed class WindowCatalog : IWindowCatalog
{
    /// <inheritdoc />
    public IReadOnlyList<GameWindowInfo> List()
    {
        var ownProcess = (uint)Environment.ProcessId;
        return WindowGeometry.InPhysicalPixels(() =>
        {
            var processNames = new Dictionary<uint, string>();
            var result = new List<GameWindowInfo>();
            foreach (var handle in EnumerateTopLevel())
            {
                if (!User32.IsWindowVisible(handle) || IsCloaked(handle)
                    || (User32.GetWindowLongPtr(handle, User32.GwlExStyle) & User32.WsExToolWindow) != 0)
                {
                    continue;
                }

                User32.GetWindowThreadProcessId(handle, out var processId);
                if (processId == ownProcess)
                {
                    continue;
                }

                var info = DescribeCore(handle, processId, processNames);
                if (info is not null && info.Title.Length > 0)
                {
                    result.Add(info);
                }
            }

            return result;
        });
    }

    /// <inheritdoc />
    public IReadOnlyList<GameWindowInfo> Find(WindowMatch match)
    {
        return List().Where(info => info.ProcessName.Equals(match.ProcessName, StringComparison.OrdinalIgnoreCase)
                                    && (string.IsNullOrEmpty(match.ClassName)
                                        || info.ClassName.Equals(match.ClassName, StringComparison.Ordinal)))
            .ToList();
    }

    /// <inheritdoc />
    public GameWindowInfo? Describe(nint handle)
    {
        return WindowGeometry.InPhysicalPixels(() =>
        {
            if (!User32.IsWindow(handle))
            {
                return null;
            }

            User32.GetWindowThreadProcessId(handle, out var processId);
            return DescribeCore(handle, processId, new Dictionary<uint, string>());
        });
    }

    /// <summary>读取窗口信息。</summary>
    private static GameWindowInfo? DescribeCore(nint handle, uint processId, Dictionary<uint, string> processNames)
    {
        if (!processNames.TryGetValue(processId, out var processName))
        {
            processName = ProcessName(processId);
            processNames[processId] = processName;
        }

        var error = WindowGeometry.CheckClientSize(handle, out var size);
        return new GameWindowInfo(handle, WindowGeometry.GetTitle(handle), processName, WindowGeometry.GetClassName(handle),
            size.Width, size.Height, WindowGeometry.GetMonitorDpi(handle), WindowGeometry.IsDpiUnaware(handle), error)
        {
            ProcessId = processId,
        };
    }

    /// <summary>进程的可执行文件名（如 YuanShen.exe），无法读取时为空。</summary>
    private static string ProcessName(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName + ".exe";
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                              or System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>窗口是否被 DWM 隐藏（如其他虚拟桌面上的窗口）。</summary>
    private static unsafe bool IsCloaked(nint handle)
    {
        int cloaked;
        return DwmApi.DwmGetWindowAttribute(handle, DwmApi.Cloaked, &cloaked, sizeof(int)) == 0 && cloaked != 0;
    }

    /// <summary>按 Z 序枚举顶层窗口。</summary>
    private static unsafe List<nint> EnumerateTopLevel()
    {
        var handles = new List<nint>();
        var gcHandle = GCHandle.Alloc(handles);
        try
        {
            User32.EnumWindows(&Collect, GCHandle.ToIntPtr(gcHandle));
        }
        finally
        {
            gcHandle.Free();
        }

        return handles;
    }

    /// <summary>EnumWindows 回调。</summary>
    [UnmanagedCallersOnly]
    private static int Collect(nint handle, nint parameter)
    {
        ((List<nint>)GCHandle.FromIntPtr(parameter).Target!).Add(handle);
        return 1;
    }
}
