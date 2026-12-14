using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>助手自主管理的同游戏跨局经验。每轮使用独立草稿，只有工作者可以落盘。</summary>
internal sealed partial class AdvisorTools
{
    /// <summary>未编辑时不返回快照，避免普通观察触发存储写入。</summary>
    internal ExperienceBook? ExperienceChanges { get; private set; }

    /// <summary>常规请求只提供条数。没有已授权的观察历史或加载失败时关闭工具。</summary>
    internal int? ExperienceCount => settings.Enabled && _history is not null
        ? (ExperienceChanges ?? input.Experiences?.Book)?.Entries.Length : null;

    /// <summary>读写均不接收路径、外部作用域或助手自行生成的证据对象。</summary>
    private static readonly JsonNode[] MemorySchemas =
    [
        JsonNode.Parse("""
            {"type":"function","function":{"name":"memory_search",
            "description":"Recall lessons from this game across runs. Omit query and id for a title index. Use id for details or query for text and alias matches. Only follow observation IDs in the same history and actions in the same run.",
            "parameters":{"type":"object","properties":{
              "query":{"type":"string"},"id":{"type":"integer","minimum":1},
              "count":{"type":"integer","minimum":1},"offset":{"type":"integer","minimum":0}
            },"additionalProperties":false}}}
            """)!,
        EditSchema(false), EditSchema(true),
        JsonNode.Parse("""
            {"type":"function","function":{"name":"memory_delete","description":"Forget an incorrect or obsolete lesson by id. Original observations remain.",
            "parameters":{"type":"object","properties":{"id":{"type":"integer","minimum":1}},"required":["id"],"additionalProperties":false}}}
            """)!,
    ];

    /// <summary>新增和修订共用字段，修订时省略的内容沿用旧值。</summary>
    private static JsonNode EditSchema(bool update)
    {
        var tool = JsonNode.Parse("""
            {"type":"function","function":{"name":"memory_save",
            "description":"Remember a reusable lesson or failure from play. The current view is linked automatically. Changes commit when the observation finishes. Exclude private data, permissions and guide text.",
            "parameters":{"type":"object","properties":{
              "title":{"type":"string"},"context":{"type":"string","description":"When this applies."},
              "experience":{"type":"string"},"verification":{"type":"string","description":"How to verify the result."},
              "aliases":{"type":"array","items":{"type":"string"},"description":"Other ways to search for this."},
              "observationIds":{"type":"array","items":{"type":"integer","minimum":1},"description":"Saved observations from read_history."},
              "actionIds":{"type":"array","items":{"type":"integer","minimum":1},"description":"Executed batches from this run."}
            },"required":["title","context","experience","verification"],"additionalProperties":false}}}
            """)!;
        if (update)
        {
            var function = tool["function"]!;
            function["name"] = "memory_update";
            function["description"] = "Revise a lesson by id. Supply changed fields or more evidence. Old evidence is retained.";
            function["parameters"]!["properties"]!["id"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 };
            function["parameters"]!["required"] = new JsonArray("id");
        }
        return tool;
    }

    /// <summary>同轮可读到刚做的修改。未知编号、无效参数或不存在的引用均不会部分生效。</summary>
    private string InvokeMemory(string name, JsonObject args)
    {
        var context = input.Experiences!;
        var book = ExperienceChanges ?? context.Book;
        var schema = MemorySchemas.Single(t => t["function"]!["name"]!.GetValue<string>() == name);
        var fields = schema["function"]!["parameters"]!["properties"]!.AsObject();
        if (args.Any(a => !fields.ContainsKey(a.Key) || a.Value is null)) return Reply("invalid_fields");
        var id = args["id"]?.GetValue<int>();
        if (name == "memory_search") return SearchExperiences(book, args, id);
        var old = book.Entries.FirstOrDefault(e => e.Id == id);
        if (name != "memory_save" && old is null) return Reply("unknown_id", id);
        var nextId = book.NextId;
        var entries = book.Entries.Where(e => e.Id != id).ToList();
        if (name != "memory_delete")
        {
            if (old is not null && args.Count == 1) return Reply("no_changes", id);
            var title = args["title"]?.GetValue<string>().Trim() ?? old?.Title;
            var condition = args["context"]?.GetValue<string>().Trim() ?? old?.Context;
            var lesson = args["experience"]?.GetValue<string>().Trim() ?? old?.Experience;
            var check = args["verification"]?.GetValue<string>().Trim() ?? old?.Verification;
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(condition) ||
                string.IsNullOrEmpty(lesson) || string.IsNullOrEmpty(check)) return Reply("missing_text");
            if (entries.FirstOrDefault(e => e.Title.Equals(title, StringComparison.OrdinalIgnoreCase)) is { } duplicate)
                return Reply("title_exists_use_memory_update", duplicate.Id);
            var aliases = args["aliases"]?.Deserialize<string[]>() ?? old?.Aliases ?? [];
            if (aliases.Any(string.IsNullOrWhiteSpace)) return Reply("invalid_alias");
            if (settings.ApiKey is { Length: > 0 } key &&
                aliases.Concat([title, condition, lesson, check]).Any(s => s.Contains(key, StringComparison.Ordinal)))
                return Reply("private_data");
            var evidence = EvidenceFor(args, context.HistoryId, _history!.Snapshot, old?.Evidence);
            if (evidence is null) return Reply("unknown_evidence_id");
            id ??= nextId++;
            entries.Add(new(id.Value, title, condition, lesson, check,
                aliases.Select(a => a.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), evidence));
        }
        ExperienceChanges = new(context.Book.Revision + 1, nextId, entries.ToArray());
        return Reply("staged", id);

        // 工具跟踪不包含检索词、经验正文或证据内容。
        string Reply(string status, int? entryId = null)
        {
            var result = new { status, id = entryId };
            Log(name, result);
            return JsonSerializer.Serialize(result, Json);
        }
    }

    /// <summary>核对真实历史。保留原引用，新动作从实发切片汇总，不能由模型填入结果或位移。</summary>
    private ExperienceEvidence[]? EvidenceFor(JsonObject args, string scope, IAdvisorHistory history,
        ExperienceEvidence[]? previous)
    {
        var run = history.Index.Run;
        var evidence = previous?.ToList() ?? [];
        var current = new ExperienceEvidence(scope, run, _frame, _turn);
        if (!evidence.Contains(current)) evidence.Add(current);
        if (args["observationIds"]?.Deserialize<int[]>() is { Length: > 0 } ids)
        {
            var page = history.Read(new("observations", ids.Length, Ids: ids));
            if (page.Missing.Length != 0 || page.Observations is null) return null;
            foreach (var (id, note) in page.Observations)
            {
                var reference = new ExperienceEvidence(scope, note.Run, note.FrameId, note.TurnId, id, note.Outcome);
                if (!evidence.Contains(reference)) evidence.Add(reference);
            }
        }
        if (args["actionIds"]?.Deserialize<int[]>() is { Length: > 0 } actions)
        {
            var page = history.Read(new("actions", actions.Length, Ids: actions));
            if (page.Missing.Length != 0 || page.Actions is null) return null;
            foreach (var batch in page.Actions)
            {
                if (evidence.Any(e => e.Run == run && e.Action?.Id == batch.Id)) continue;
                var slices = batch.Slices;
                var action = new ExperienceAction(batch.Id, slices.SelectMany(s => s.Keys).Distinct().ToArray(),
                    slices.Sum(s => (long)s.Dx), slices.Sum(s => (long)s.Dy), slices.Sum(s => (long)s.Wheel));
                evidence.Add(new(scope, run, batch.Id, Action: action));
            }
        }
        return evidence.ToArray();
    }

    /// <summary>无查询只列标题。按编号或文字查详情时标明旧编号能否在当前历史中使用。</summary>
    private string SearchExperiences(ExperienceBook book, JsonObject args, int? id)
    {
        var query = args["query"]?.GetValue<string>().Trim();
        var count = args["count"]?.GetValue<int>();
        var offset = args["offset"]?.GetValue<int>() ?? 0;
        if (count is <= 0 || offset < 0 || id is <= 0 || id.HasValue && !string.IsNullOrEmpty(query))
            throw new ArgumentException("Invalid memory search.");
        var index = id is null && string.IsNullOrEmpty(query);
        var matches = id.HasValue ? book.Entries.Where(e => e.Id == id) :
            index ? book.Entries.Reverse() : ExperienceSearch.Find(book.Entries, query!);
        var rows = matches.ToArray();
        var page = rows.Skip(offset).Take(count ?? rows.Length).ToArray();
        Log("memory_search", new { index, total = rows.Length, returned = page.Length });
        return JsonSerializer.Serialize(new
        {
            total = rows.Length,
            results = page.Select(e => index ? (object)new { e.Id, e.Title } : new
            {
                e.Id, e.Title, e.Context, e.Experience, e.Verification, e.Aliases,
                evidence = e.Evidence.Select(r => new
                {
                    sameHistory = r.HistoryId == input.Experiences!.HistoryId, sameRun = r.Run == input.History!.Index.Run,
                    r.Run, r.FrameId, r.TurnId, r.ObservationId, r.Outcome, r.Action,
                }),
            }),
        }, Json);
    }
}
