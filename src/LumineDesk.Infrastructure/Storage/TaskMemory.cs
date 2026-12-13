using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Storage;

/// <summary>按任务隔离的本地摘要，不将游戏名、指令或服务地址拼入路径。</summary>
public sealed class TaskMemory(string directory) : ITaskMemory
{
    /// <summary>稳定的作用域文件名。</summary>
    private string FileName(string scope) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))) + ".json");

    /// <inheritdoc />
    public ProgressNote[] Load(string scope)
    {
        var path = FileName(scope);
        if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024)
        {
            return [];
        }

        return (JsonSerializer.Deserialize<ProgressNote[]>(File.ReadAllText(path)) ?? [])
            .Where(item => item is not null).TakeLast(12).ToArray();
    }

    /// <inheritdoc />
    public void Save(string scope, ProgressNote[] notes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        AtomicFile.WriteAllText(FileName(scope), JsonSerializer.Serialize(notes.TakeLast(12)), token);
    }
}
