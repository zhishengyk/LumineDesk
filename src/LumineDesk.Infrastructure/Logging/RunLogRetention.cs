using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace LumineDesk.Infrastructure.Logging;

/// <summary>只管理执行目录中自行生成的日志。按已写字节估算剩余空间，避免每帧枚举目录。</summary>
internal sealed partial class RunLogRetention(string path, int maxRuns, long limit, ILogger logger)
{
    /// <summary>长局保留若干完整分段，小容量下也能逐步淘汰最早的记录。</summary>
    private readonly long _segmentBytes = Math.Min(128L << 20, Math.Max(1, limit / 4));

    /// <summary>距离下次容量复查还可写入的字节数。</summary>
    private long _remaining;

    /// <summary>本局单调递增的分段编号，早期分段删除后也不复用。</summary>
    private int _part;

    /// <summary>外部读取器可能短时禁止文件改名，失败时推迟重试。</summary>
    private long _retryAfter;

    /// <summary>主文件、事件、配置、分段都必须有完整时间戳和已知后缀。</summary>
    [GeneratedRegex(@"\A(?<main>general_game_async_(?<stamp>[0-9]{8}_[0-9]{6}_[0-9]{6})\.jsonl)(?:\.(?:events|server|(?<part>part[0-9]{8}))\.jsonl)?\z")]
    private static partial Regex LogName();

    /// <summary>写完一整行后检查容量，主日志和事件共用预算。</summary>
    public void Account(long bytes)
    {
        if (limit > 0 && Interlocked.Add(ref _remaining, -bytes) < 0)
            Prune();
    }

    /// <summary>服务端配置由启动线程写入，下一条日志按实际文件大小重新计量。</summary>
    public void Invalidate() => Interlocked.Exchange(ref _remaining, 0);

    /// <summary>在下一行开始前封存上一段。改名失败时保留原写入句柄，继续追加。</summary>
    public FileStream RotateIfFull(FileStream current)
    {
        if (limit <= 0 || current.Position < _segmentBytes || current.Position < _retryAfter)
            return current;

        var part = path + ".part" + (++_part).ToString("D8", CultureInfo.InvariantCulture) + ".jsonl";
        try
        {
            File.Move(path, part);
            FileStream next;
            try
            {
                next = OpenMain(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                File.Move(part, path);
                throw;
            }

            current.Dispose();
            _retryAfter = 0;
            Invalidate();
            return next;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _retryAfter = current.Position + Math.Min(4L << 20, _segmentBytes);
            logger.LogWarning(ex, "Could not rotate execution log {Path}", path);
            return current;
        }
    }

    /// <summary>独占写入新主文件，允许读者访问和本线程重命名，禁止覆盖已有路径。</summary>
    public static FileStream OpenMain(string file) =>
        new(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, 1 << 16);

    /// <summary>先清理整局，最后才清理当前运行已经关闭的最早分段。任何清理故障都不阻止游戏继续。</summary>
    public void Prune()
    {
        if (maxRuns <= 0 && limit <= 0)
            return;

        // 文件暂时被占用或单条记录过大时，避免每帧都重试。
        _remaining = Math.Min(4L << 20, _segmentBytes);
        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                return;

            var groups = new SortedDictionary<string, List<FileInfo>>(StringComparer.Ordinal);
            var current = Path.GetFileName(path);
            var parts = new List<FileInfo>();
            long total = 0;
            foreach (var file in directory.EnumerateFiles("general_game_async_*.jsonl", SearchOption.TopDirectoryOnly))
            {
                var match = LogName().Match(file.Name);
                if (!match.Success || !DateTime.TryParseExact(match.Groups["stamp"].Value,
                        "yyyyMMdd_HHmmss_ffffff", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    continue;
                // Windows 目录枚举中的长度可能落后于尚未关闭的文件。
                file.Refresh();
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                total += file.Length;
                var main = match.Groups["main"].Value;
                if (main == current)
                {
                    if (match.Groups["part"].Success)
                        parts.Add(file);
                    continue;
                }

                if (!groups.TryGetValue(main, out var files))
                    groups[main] = files = [];
                files.Add(file);
            }

            var count = groups.Count + 1;
            foreach (var files in groups.Values)
            {
                if ((maxRuns <= 0 || count <= maxRuns) && (limit <= 0 || total <= limit))
                    break;
                if (RemoveClosed(files, ref total))
                    count--;
            }

            if (limit <= 0)
                return;
            foreach (var part in parts.OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                if (total <= limit)
                    break;
                RemoveClosed([part], ref total);
            }

            if (total <= limit)
                _remaining = limit - total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not inspect execution logs for {Path}", path);
        }
    }

    /// <summary>整组探测文件占用，主文件仍在写入时保留它的旁路记录。只扣除成功删除的字节。</summary>
    private bool RemoveClosed(List<FileInfo> files, ref long total)
    {
        try
        {
            foreach (var file in files)
            {
                using var probe = file.Open(FileMode.Open, FileAccess.Read, FileShare.None);
            }
            foreach (var file in files)
            {
                var bytes = file.Length;
                file.Delete();
                total -= bytes;
            }
            logger.LogInformation("Pruned {Count} execution log file(s) including {Path}", files.Count, files[0].Name);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Kept busy or inaccessible execution log {Path}", files[0].Name);
            return false;
        }
    }
}
