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

    /// <summary>历史引用与原始文件共用同一标识，避免把目标或服务地址复制到经验里。</summary>
    private static string ScopeId(string scope) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));

    /// <summary>稳定的作用域文件名。</summary>
    private string FileName(string scope) => Path.Combine(directory, ScopeId(scope) + ".json");

    /// <summary>只按游戏隔离经验，与目标、服务地址及模型无关。</summary>
    private string ExperiencePath(string game) => Path.Combine(directory, "Experiences", ScopeId(game) + ".json");

    /// <summary>新游戏从空目录开始。已有文件的格式或编号异常时保留原件。</summary>
    private static ExperienceBook ReadBook(string path)
    {
        if (!File.Exists(path)) return new(0, 1, []);
        var book = JsonSerializer.Deserialize<ExperienceBook>(File.ReadAllText(path));
        if (book is not { Revision: > 0, NextId: > 0, Entries: not null } ||
            book.Entries.Any(e => e is null || e.Id < 1 || e.Id >= book.NextId ||
                string.IsNullOrWhiteSpace(e.Title) || string.IsNullOrWhiteSpace(e.Context) ||
                string.IsNullOrWhiteSpace(e.Experience) || string.IsNullOrWhiteSpace(e.Verification) ||
                e.Aliases is null || e.Aliases.Any(string.IsNullOrWhiteSpace) ||
                e.Evidence is not { Length: > 0 } || e.Evidence.Any(r => r is null || string.IsNullOrEmpty(r.HistoryId))) ||
            book.Entries.DistinctBy(e => e.Id).Count() != book.Entries.Length)
            throw new InvalidDataException("Invalid experience book.");
        return book;
    }

    /// <inheritdoc />
    public ExperienceContext LoadExperiences(string game, string scope)
    {
        lock (_gate) return new(ScopeId(scope), ReadBook(ExperiencePath(game)));
    }

    /// <inheritdoc />
    public void SaveExperiences(string game, ExperienceBook changes, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var path = ExperiencePath(game);
            if (ReadBook(path).Revision != changes.Revision - 1)
                throw new InvalidOperationException("Experience book changed during the observation.");
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(changes), token);
        }
    }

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
