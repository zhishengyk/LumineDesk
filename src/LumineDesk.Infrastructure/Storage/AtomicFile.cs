using System.Text;

namespace LumineDesk.Infrastructure.Storage;

/// <summary>
/// 原子写文件：先写临时文件并刷盘，再替换目标文件，进程中途退出不会留下半截文件。
/// </summary>
public static class AtomicFile
{
    /// <summary>UTF-8 无 BOM。</summary>
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    /// <summary>原子写入文本。</summary>
    public static void WriteAllText(string path, string text, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Utf8.GetBytes(text);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}
