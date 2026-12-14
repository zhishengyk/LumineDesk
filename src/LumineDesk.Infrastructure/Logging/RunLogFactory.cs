using LumineDesk.Core.Ports;
using Microsoft.Extensions.Logging;

namespace LumineDesk.Infrastructure.Logging;

/// <summary>
/// 创建 JSONL 执行日志，文件名与原版相同：general_game_async_&lt;时间戳&gt;.jsonl。
/// 创建前按文件名中的时间戳清理较早的运行，只保留最近若干次。
/// </summary>
public sealed class RunLogFactory(ILoggerFactory loggerFactory, IFrameArchive? archive = null) : IRunLogFactory
{
    /// <summary>日志文件名前缀。</summary>
    private const string FilePrefix = "general_game_async_";

    /// <summary>与主日志同名的旁路文件后缀（服务端配置、运行事件）。</summary>
    private static readonly string[] SidecarSuffixes = [".server.jsonl", ".events.jsonl"];

    /// <summary>工厂自己的日志。</summary>
    private readonly ILogger _logger = loggerFactory.CreateLogger<RunLogFactory>();

    /// <inheritdoc />
    public IRunLog Create(string directory, int maxRuns, out string path)
    {
        Directory.CreateDirectory(directory);
        if (maxRuns > 0)
        {
            // 新日志马上要创建，所以旧运行只保留 maxRuns - 1 次。
            Prune(directory, maxRuns - 1);
        }

        path = Path.GetFullPath(Path.Combine(directory, $"{FilePrefix}{DateTime.Now:yyyyMMdd_HHmmss_ffffff}.jsonl"));
        return new JsonlRunLog(path, loggerFactory.CreateLogger<JsonlRunLog>(), archive);
    }

    /// <summary>
    /// 删除较早的运行，只保留最近 <paramref name="keep"/> 次。文件名中的时间戳定长，按文件名排序即按时间排序。
    /// 删除失败（如文件被占用）只记警告，不影响本次运行。
    /// </summary>
    /// <param name="directory">日志目录。</param>
    /// <param name="keep">保留的旧运行数。</param>
    private void Prune(string directory, int keep)
    {
        // 1. 找出主日志（排除旁路文件），按时间从新到旧排序。
        var runs = Directory.EnumerateFiles(directory, FilePrefix + "*.jsonl")
            .Where(file => !SidecarSuffixes.Any(suffix => file.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .Skip(keep)
            .ToList();

        // 2. 删除超出数量的运行，连同它们的旁路文件。
        foreach (var run in runs)
        {
            foreach (var file in SidecarSuffixes.Select(suffix => run + suffix).Prepend(run))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(exception, "Failed to delete old execution log {Path}", file);
                }
            }
        }

        if (runs.Count > 0)
        {
            _logger.LogInformation("Removed {Count} old execution log(s) from {Directory}", runs.Count, directory);
        }
    }
}
