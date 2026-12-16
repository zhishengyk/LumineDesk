using System.Text;
using System.Text.RegularExpressions;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>按游戏发现本地只读技能。只在助手工作线程读取，模型不能指定文件路径。</summary>
public sealed class SkillLibrary(string root)
{
    /// <summary>只有名称和简介用于发现。索引和分节文件按调用单独读取。</summary>
    internal sealed record Skill(string Name, string Description);

    /// <summary>从目录到文件逐级检查，拒绝重解析点和非预期的文件类型。</summary>
    private static bool Regular(string path, bool directory) =>
        (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) ==
        (directory ? FileAttributes.Directory : 0);

    /// <summary>允许缺少技能目录，安装或编辑期间的文件错误不应中断游戏。</summary>
    private static bool Unavailable(Exception error) =>
        error is IOException or UnauthorizedAccessException or DecoderFallbackException;

    /// <summary>只取当前游戏的有效文件头。单个文件损坏不影响其他技能。</summary>
    internal Skill[] Discover(string game)
    {
        if (!Regex.IsMatch(game, @"\A[a-zA-Z0-9_-]+\z")) return [];
        var directory = Path.Combine(root, game);
        if (!Directory.Exists(directory)) return [];
        var result = new List<Skill>();
        try
        {
            if (!Regular(root, true) || !Regular(directory, true)) return [];
            foreach (var folder in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(folder);
                if (ReadManifest(folder, name, false).Header is { } header) result.Add(header);
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { return []; }
        return result.ToArray();
    }

    /// <summary>支持单行名称和简介。读取目录时在文件头结束处停止。</summary>
    private static (Skill? Header, string? Index) ReadManifest(string folder, string name, bool body)
    {
        if (!Regex.IsMatch(name, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z")) return default;
        var path = Path.Combine(folder, "SKILL.md");
        try
        {
            if (!Regular(folder, true) || !Regular(path, false)) return default;
            using var reader = new StreamReader(path, new UTF8Encoding(false, true));
            if (reader.ReadLine() != "---") return default;
            string? id = null, description = null;
            while (reader.ReadLine() is { } line)
            {
                if (line == "---")
                {
                    if (id != name || string.IsNullOrWhiteSpace(description)) return default;
                    return (new(name, description), body ? reader.ReadToEnd().Trim() : null);
                }
                if (line.StartsWith("name:", StringComparison.Ordinal)) id = line[5..].Trim();
                if (line.StartsWith("description:", StringComparison.Ordinal)) description = line[12..].Trim();
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { }
        return default;
    }

    /// <summary>仅打开索引明确链接的同名章节。缺失或名称不符时不回传其他正文。</summary>
    internal string? Read(string game, Skill skill, string? section)
    {
        if (!Regex.IsMatch(game, @"\A[a-zA-Z0-9_-]+\z")) return null;
        var directory = Path.Combine(root, game);
        var folder = Path.Combine(directory, skill.Name);
        try
        {
            if (!Regular(root, true) || !Regular(directory, true)) return null;
            var (header, index) = ReadManifest(folder, skill.Name, true);
            if (header != skill || string.IsNullOrEmpty(index)) return null;
            if (section is null) return index;
            if (!Regex.IsMatch(section, @"\A[\p{L}\p{Nd}_-]+\z") ||
                !index.Contains($"[{section}](references/{section}.md)", StringComparison.Ordinal)) return null;
            var references = Path.Combine(folder, "references");
            var path = Path.Combine(references, section + ".md");
            if (!Regular(references, true) || !Regular(path, false)) return null;
            return File.ReadAllText(path, new UTF8Encoding(false, true)).Trim();
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }
}
