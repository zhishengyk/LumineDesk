using System.Globalization;
using LumineDesk.Core.Ports;
using Microsoft.Extensions.Logging;

namespace LumineDesk.Infrastructure.Logging;

/// <summary>按会话为 JSONL 写入线程创建独立的执行日志和保留策略。</summary>
public sealed class RunLogFactory(ILoggerFactory loggerFactory, IFrameArchive? archive = null) : IRunLogFactory
{
    /// <inheritdoc />
    public IRunLog Create(string directory, int maxRuns, int maxMegabytes, out string path)
    {
        Directory.CreateDirectory(directory);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_ffffff", CultureInfo.InvariantCulture);
        path = Path.GetFullPath(Path.Combine(directory, $"general_game_async_{stamp}.jsonl"));
        var logger = loggerFactory.CreateLogger<JsonlRunLog>();
        var retention = new RunLogRetention(path, maxRuns, (long)Math.Max(0, maxMegabytes) << 20, logger);
        return new JsonlRunLog(path, logger, archive, retention);
    }
}
