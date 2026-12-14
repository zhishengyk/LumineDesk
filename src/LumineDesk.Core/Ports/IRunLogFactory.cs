namespace LumineDesk.Core.Ports;

/// <summary>
/// 创建执行日志（Infrastructure 实现）。
/// </summary>
public interface IRunLogFactory
{
    /// <summary>
    /// 在目录下创建带时间戳的 JSONL 日志，按运行数和总容量清理旧记录。
    /// </summary>
    /// <param name="directory">日志目录。</param>
    /// <param name="maxRuns">保留的运行数，非正数关闭次数限制。</param>
    /// <param name="maxMegabytes">所有执行日志的总容量（MiB），非正数关闭容量限制。</param>
    /// <param name="path">实际的日志文件路径。</param>
    IRunLog Create(string directory, int maxRuns, int maxMegabytes, out string path);
}
