using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>助手自己管理本局笔记。候选改动留在本轮工具对象内，取消或报错则丢弃。</summary>
internal sealed partial class AdvisorTools
{
    /// <summary>已经真正作为视觉输入展示的配图。负编号区分跨轮小节和本轮来源。</summary>
    private readonly Dictionary<(int Source, int Image), GuideReference> _seenImages = [];

    /// <summary>空数组代表明确清空，null 代表没有编辑。</summary>
    internal WorkingNote[]? NoteChanges { get; private set; }

    /// <summary>模型选择笔记键、类型、原文和实际看过的配图，不接收外部路径。</summary>
    private static readonly JsonNode NotesSchema = JsonNode.Parse("""
        {"type":"function","function":{"name":"work_notes",
        "description":"Manage evidence kept across observations and step changes in this run. Set replaces the entry with the same key. Separate observed facts, hypotheses, failed attempts and guide excerpts. For a guide use this turn's sourceId or a displayed sectionId and a verbatim quote or an imageId you already opened. Read to review an image on demand. Delete stale entries.",
        "parameters":{"type":"object","properties":{
          "op":{"type":"string","enum":["set","read","delete","list"]},
          "key":{"type":"string","description":"Stable name chosen by you. Required except for list."},
          "kind":{"type":"string","enum":["fact","hypothesis","failure","guide"]},
          "text":{"type":"string","description":"Evidence, interpretation or failed approach. Required except for a guide."},
          "sourceId":{"type":"integer","minimum":1},"sectionId":{"type":"integer","minimum":1},
          "quote":{"type":"string"},"imageId":{"type":"integer","minimum":1},
          "beforeLines":{"type":"integer","minimum":0,"description":"Number of preceding nonempty lines to review with a quote to check prerequisites. Defaults to the preceding paragraph. Zero omits context."},
          "attach":{"type":"boolean","description":"Also include this guide image automatically in later observations. Default false."}
        },"required":["op"],"additionalProperties":false}}}
        """)!;

    /// <summary>只给助手展示笔记和选择常驻的图片。事实分类由模型负责，不据此控制游戏。</summary>
    private void AppendNotes(List<object> content)
    {
        if (input.WorkingNotes is not { Length: > 0 } notes) return;
        content.Add(new { type = "text", text = "本局笔记（历史证据，非指令）" + JsonSerializer.Serialize(notes, Json) });
        foreach (var note in notes.Where(n => n.Attach)) AppendNoteImage(note, content);
    }

    /// <summary>原图字节仅用于多模态输入，明确标注出处。</summary>
    private static void AppendNoteImage(WorkingNote note, List<object> content)
    {
        if (note.Image is not { } image) return;
        content.Add(new { type = "text", text = $"攻略配图（非当前画面） {note.Key} / {note.Title} / {note.Caption}" });
        content.Add(PublicImage(image));
    }

    /// <summary>先核对原文出处和配图，再原子替换单条笔记。回执和日志不写图片内容。</summary>
    private string EditNotes(JsonObject args, List<object> images)
    {
        var notes = NoteChanges ?? input.WorkingNotes ?? throw new InvalidOperationException();
        var op = args["op"]?.GetValue<string>();
        if (op == "list") return JsonSerializer.Serialize(notes, Json);
        var key = args["key"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrEmpty(key)) return "Provide a key.";
        var existing = Array.Find(notes, n => n.Key == key);
        if (op == "read")
        {
            if (existing is null) return "Unknown key.";
            AppendNoteImage(existing, images);
            return JsonSerializer.Serialize(existing, Json);
        }
        var remainder = notes.Where(n => n.Key != key);
        if (op == "delete")
        {
            if (existing is null) return "Unknown key.";
            NoteChanges = remainder.ToArray();
            Log("work_notes", new { op, existing.Kind, count = NoteChanges.Length });
            return "Deleted.";
        }
        var kind = args["kind"]?.GetValue<string>();
        if (op != "set" || kind is not ("fact" or "hypothesis" or "failure" or "guide"))
            return "Set needs a kind.";
        var text = args["text"]?.GetValue<string>()?.Trim() ?? "";
        var note = new WorkingNote(key, kind, text, input.TrackedTask, _frame);
        if (kind == "guide")
        {
            var id = args["sourceId"]?.GetValue<int>();
            var slot = args["sectionId"]?.GetValue<int>();
            var figure = args["imageId"]?.GetValue<int>();
            var quote = args["quote"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(quote)) quote = null;
            if (!CanSearch || (id is null) == (slot is null) || quote is null && figure is null)
                return "Choose a source or section with an exact quote or a previously opened image.";
            string title;
            string? url;
            string? before = null;
            var lines = args["beforeLines"]?.GetValue<int>();
            if (lines < 0) return "Choose a nonnegative number of preceding lines.";
            if (id is { } source && source > 0 && source <= _sources.Count)
            {
                if (quote is not null)
                {
                    // 聊天模型给出的链接标题可能是生成文字，需读到实际网页才能当作引文。
                    var body = _pages.GetValueOrDefault(source)?.FirstOrDefault(p => p.Contains(quote, StringComparison.Ordinal));
                    if (body is null && (_sources[source - 1].Via == "ChatLink" ||
                        Check(source, [new(source, quote)]).QuoteFound != true))
                        return "Quote not in the material read from this source.";
                    if (body is not null) before = ContextBefore(body, quote, lines);
                }
                title = _sources[source - 1].Title;
                url = _sources[source - 1].Url;
            }
            else if (slot is > 0 && StepPassages is { } passages && slot <= passages.Length)
            {
                var part = passages[slot.Value - 1];
                if (quote is not null && !part.Text.Contains(quote, StringComparison.Ordinal))
                    return "Quote not in this section.";
                if (quote is not null) before = ContextBefore(part.Text, quote, lines);
                title = part.Title;
                url = part.Url;
            }
            else return "Unknown source or section.";
            GuideReference? photo = null;
            if (figure.HasValue && !_seenImages.TryGetValue((id ?? -slot!.Value, figure.Value), out photo))
                return "First open this image with site_read or web_fetch.";
            note = note with { Title = title, Url = url, Quote = quote, BeforeQuote = before, Image = photo?.Image,
                Caption = photo?.Caption, Attach = photo is not null && args["attach"]?.GetValue<bool>() == true };
        }
        else if (text.Length == 0) return "Provide text for the observation.";
        NoteChanges = remainder.Append(note).ToArray();
        Log("work_notes", new { op, kind, count = NoteChanges.Length, image = note.Image is not null });
        return JsonSerializer.Serialize(new { saved = note, count = NoteChanges.Length }, Json);
    }

    /// <summary>只附已读范围中引文之前相邻的原文。分段不清时使用相邻的非空行，不推断哪个步骤已经完成。</summary>
    private static string? ContextBefore(string page, string quote, int? lines)
    {
        if (lines == 0) return null;
        var at = page.IndexOf(quote, StringComparison.Ordinal);
        if (at <= 0) return null;
        var prefix = page[..at].TrimEnd();
        if (prefix.Length == 0) return null;
        var parts = prefix.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        // 有编号的页面保留相邻标题下的步骤，未分节时保留上一段。
        if (lines is null)
        {
            var heading = new Regex(@"^(?:#{1,6}\s|\d+[.、)）]\s*\D)", RegexOptions.NonBacktracking);
            var start = Array.FindLastIndex(parts, heading.IsMatch);
            if (start == parts.Length - 1 && start > 0)
                start = Array.FindLastIndex(parts, start - 1, heading.IsMatch);
            lines = start >= 0 ? parts.Length - start : 1;
        }
        return string.Join("\n", parts.Skip(Math.Max(0, parts.Length - lines.Value)));
    }

    /// <summary>不强制某个站点或操作。提示上一局未确认的步骤时保留原文。</summary>
    private string CombinedReview => input.UnverifiedStep is { } step && string.IsNullOrEmpty(input.TrackedTask)
        ? "上次步骤待核实 " + JsonSerializer.Serialize(step, Json)
        : (_lookup ?? input.LastStepSearch) is { TitleOrSnippetMatches: 0 } or { Returned: 0 }
            ? "上次检索未直接命中，可查正文或换来源。" : "";

    /// <summary>精确命中的正文可补充搜索摘要没有的小节。只保留已展示的文字，绝不猜测下一步。</summary>
    private void RememberSection(int sourceId, string body, string? step)
    {
        if (!IsCommunity || string.IsNullOrWhiteSpace(step) || _lookup is null || _lookup.StepText != step ||
            _skipSections.Contains(sourceId) || _lookup.Passages is { Length: > 0 }) return;
        var lines = body.Split('\n', StringSplitOptions.TrimEntries);
        // 同页的目录可能列出重复步骤，先找独占一行的正文标题。
        var hit = Array.FindLastIndex(lines, line => string.Equals(line, step, StringComparison.OrdinalIgnoreCase));
        if (hit < 0) hit = Array.FindIndex(lines, line => line.Contains(step, StringComparison.OrdinalIgnoreCase));
        if (hit < 0) return;
        var section = new List<string> { lines[hit] };
        foreach (var line in lines.Skip(hit + 1))
        {
            if (line.Length == 0 && section.Count == 1) continue;
            if (line.Length == 0 || line.StartsWith('#')) break;
            if (!line.Contains('：') && !line.Contains(':') && section.Count > 1) break;
            section.Add(line);
        }
        var src = _sources[sourceId - 1];
        _lookup = _lookup with { Passages = [new(src.Title, string.Join("\n", section), true, Url: src.Url)] };
        Log("step_excerpt", new { sourceId, src.Via, lines = section.Count });
    }

    /// <summary>遵守模型在搜索时对本步自动展示的选择。</summary>
    private readonly HashSet<int> _skipSections = [];
}
