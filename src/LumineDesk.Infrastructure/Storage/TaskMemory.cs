using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Storage;

/// <summary>按任务隔离的本地摘要，不将游戏名、指令或服务地址拼入路径。</summary>
public sealed class TaskMemory(string directory) : ITaskMemory
{
    /// <summary>同一条尝试的结果以相同编号追加。</summary>
    private sealed record Entry(int Id, ProgressNote Note);

    /// <summary>串行化跨暂停的加载与写入，不在游戏线程访问此锁。</summary>
    private readonly object _gate = new();

    /// <summary>稳定的作用域文件名。</summary>
    private string FileName(string scope) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))) + ".json");

    /// <inheritdoc />
    public ProgressNote[] Load(string scope)
    {
        var path = FileName(scope);
        lock (_gate)
        {
            var notes = new List<ProgressNote>();
            if (File.Exists(path) && new FileInfo(path).Length <= 256 * 1024)
            {
                // 旧版文件作为只读前缀，升级后不覆盖用户的旧记录。
                notes.AddRange((JsonSerializer.Deserialize<ProgressNote[]>(File.ReadAllText(path)) ?? [])
                    .Where(note => note is not null));
            }

            var journal = Path.ChangeExtension(path, ".jsonl");
            if (File.Exists(journal))
            {
                foreach (var line in File.ReadLines(journal))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        if (JsonSerializer.Deserialize<Entry>(line) is not { Id: > 0, Note: not null } entry) continue;
                        if (entry.Id <= notes.Count) notes[entry.Id - 1] = entry.Note;
                        else notes.Add(entry.Note);
                    }
                    catch (JsonException) { /* 忽略中断写入的单条记录。 */ }
                }
            }

            return notes.ToArray();
        }
    }

    /// <inheritdoc />
    public void Append(string scope, int id, ProgressNote note, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);
            var path = Path.ChangeExtension(FileName(scope), ".jsonl");
            File.AppendAllText(path, "\n" + JsonSerializer.Serialize(new Entry(id, note)) + "\n");
        }
    }
}
