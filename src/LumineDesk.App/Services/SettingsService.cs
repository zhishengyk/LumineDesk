using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using LumineDesk.Core.Configuration;
using LumineDesk.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace LumineDesk.App.Services;

/// <summary>
/// 持有当前设置。界面线程修改 <see cref="Current"/> 后调用 <see cref="RequestSave"/>，500 ms 内没有新的修改才写盘（原子替换）。
/// 会话使用 <see cref="Snapshot"/> 得到的深拷贝，运行期间修改设置不影响正在运行的会话。
/// </summary>
public sealed class SettingsService
{
    /// <summary>防抖间隔。</summary>
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>设置存储。</summary>
    private readonly SettingsStore _store;

    /// <summary>日志。</summary>
    private readonly ILogger<SettingsService> _logger;

    /// <summary>防抖计时器（界面线程）。</summary>
    private readonly DispatcherTimer _timer;

    /// <summary>上次读取或成功保存时的界面快照。不能用合并后的磁盘值代替，否则下次会误判为界面修改。</summary>
    private AppSettings? _lastSaved;

    /// <summary>读取设置；首次启动生成本地 JSON；文件损坏时备份为 .broken 并使用默认值。</summary>
    public SettingsService(SettingsStore store, ILogger<SettingsService> logger, Composition.AppPaths paths)
    {
        _store = store;
        _logger = logger;
        try
        {
            Current = store.Load();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Cannot read {Path}; using defaults", paths.SettingsFile);
            if (exception is JsonException)
            {
                TryBackup(paths.SettingsFile);
            }

            Current = new AppSettings();
        }

        _timer = new DispatcherTimer { Interval = SaveDelay };
        _timer.Tick += (_, _) => Flush();

        // 首次启动或移走损坏的文件后创建默认配置。已有文件只建立比较基线。
        if (File.Exists(paths.SettingsFile))
        {
            _lastSaved = Snapshot();
        }
        else
        {
            Flush();
        }
    }

    /// <summary>当前设置，只在界面线程上读写。</summary>
    public AppSettings Current { get; }

    /// <summary>请求保存（防抖）。</summary>
    public void RequestSave()
    {
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>保存本地变化。写入失败时保留原快照，下一次防抖或退出时可重试。</summary>
    public void Flush()
    {
        _timer.Stop();
        try
        {
            _store.Save(Current, _lastSaved);
            _lastSaved = Snapshot();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Cannot save settings: {Message}", exception.Message);
        }
    }

    /// <summary>当前设置的深拷贝，交给会话使用。</summary>
    public AppSettings Snapshot()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Current, SettingsStore.SerializerOptions);
        return JsonSerializer.Deserialize<AppSettings>(bytes, SettingsStore.SerializerOptions)!;
    }

    /// <summary>仅在启动时将无法解析的文件改名备份。若失败则保留原件，后续保存仍须检查磁盘内容。</summary>
    private static void TryBackup(string path)
    {
        try
        {
            File.Move(path, path + ".broken", overwrite: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
