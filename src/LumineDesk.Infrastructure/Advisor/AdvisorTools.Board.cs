using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>为同一助手保存对象、验证和执行历史。只解析明确的编辑，不推断画面内容或决定操作。</summary>
internal sealed partial class AdvisorTools
{
    /// <summary>本轮未提交的变更。整轮被取消时随工具实例丢弃。</summary>
    private readonly List<SceneChange> _boardEdits = [];

    /// <summary>连续工具调用使用本轮更新后的稳定编号。</summary>
    private SceneObject[] CurrentBoard => _boardChanges ?? input.Board ?? [];

    /// <summary>按助手上轮选择折叠暂时无关的对象，留出可用于回查的编号。</summary>
    private IEnumerable<object>? BoardView() => input.Board?.Select<SceneObject, object>(item =>
        item.Background ? new { item.Id, item.Name, item.Background } : item);

    /// <summary>按需查看同一步内的旧版本。时间线不进入每一轮的默认提示。</summary>
    private static readonly JsonNode ReadBoardSchema = JsonNode.Parse("""
        {"type":"function","function":{"name":"read_board",
         "description":"查本步对象历史、已否证假设与介入回执。按需用 archive_frames 和 read_history 核对原图和输入。",
         "parameters":{"type":"object","properties":{"id":{"type":"string","description":"对象编号或旧名，省略查全部。"},
          "fromFrame":{"type":"integer","minimum":1},"toFrame":{"type":"integer","minimum":1}},
          "additionalProperties":false}}}
        """)!;

    /// <summary>观察、建议与介入使用同一编辑协议。已有条目只传变化字段。</summary>
    private static readonly JsonNode BoardSchema = JsonNode.Parse("""
        {"type":"array","description":"本步对象增量。旧对象复用 @编号，新对象以地标命名。看不见时保留。",
         "items":{"type":"object","properties":{
           "id":{"type":"string"},"name":{"type":"string","description":"改名，保留旧名。"},
           "mergeFrom":{"type":"array","items":{"type":"string"},"description":"确认同物后并入的旧编号，提供当前实测。"},
           "observed":{"type":"string","description":"可见事实、相对位置、实测交互。"},
           "target":{"type":"string","description":"可核验的目标条件。"},
           "background":{"type":"boolean","description":"暂时无关设 true 只列编号和名称，read_board 查详情，false 恢复。"},
           "check":{"type":"string","enum":["met","unmet","unknown"],"description":"按本次 observed 判定该条件。"},
           "test":{"type":"object","description":"提出假设写 claim 和 predict。核验原假设只填 status 和 evidence，说明实发输入和前后变化。",
             "properties":{"claim":{"type":"string"},"predict":{"type":"string"},
              "status":{"type":"string","enum":["pending","supported","refuted","inconclusive"]},
              "evidence":{"type":"string"}},"additionalProperties":false},
           "avoid":{"type":"string","description":"已否证的尝试。"},"remove":{"type":"boolean"}},
           "required":["id"],"additionalProperties":false}}
        """)!;

    /// <summary>给直接介入工具增加可选的对象引用。该引用只负责关联回执。</summary>
    private static void AddSceneFields(JsonNode schema)
    {
        var fields = schema["function"]!["parameters"]!["properties"]!;
        fields["board"] = BoardSchema.DeepClone();
        fields["objectId"] = new JsonObject { ["type"] = "string", ["description"] = "本次操作的对象编号或名称，用于关联输入回执。" };
    }

    /// <summary>身份只按精确编号或已确认的名字解析，绝不依靠颜色、位置相似度自动合并。</summary>
    private static SceneObject? FindObject(IEnumerable<SceneObject> items, string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : items.FirstOrDefault(o =>
            o.Id == key || o.Name == key || o.Aliases?.Contains(key, StringComparer.Ordinal) == true);

    /// <summary>查询时追溯合并前的编号。保留当时的状态，不把旧名的历史改写成当前状态。</summary>
    private string ReadBoard(JsonObject args)
    {
        var key = args["id"]?.GetValue<string>().Trim();
        var from = args["fromFrame"]?.GetValue<int>() ?? 0;
        var to = args["toFrame"]?.GetValue<int>() ?? _frame;
        var entries = (input.BoardHistory ?? []).Concat(_boardEdits);
        var current = FindObject(CurrentBoard, key);
        var owner = current ?? entries.LastOrDefault(e => FindObject([e.Item], key) is not null)?.Item;
        var history = entries.Where(e => e.Frame >= from && e.Frame <= to &&
            (string.IsNullOrEmpty(key) || e.Item.Id == owner?.Id || owner?.Aliases?.Contains(e.Item.Id) == true)).ToArray();
        Log("read_board", new { id = owner?.Id, from, to, returned = history.Length });
        return JsonSerializer.Serialize(new { current, history }, Json);
    }

    /// <summary>保留提出预测的时间。改变假设或预期即开启新试验，不继承旧结论。</summary>
    private SceneTest? UpdateTest(JsonObject change, SceneTest? old)
    {
        if (change["test"] is not JsonObject test) return old;
        var claim = test["claim"]?.GetValue<string>().Trim() ?? old?.Claim;
        var predict = test["predict"]?.GetValue<string>().Trim() ?? (claim == old?.Claim ? old?.Predict : null);
        if (string.IsNullOrEmpty(claim) || string.IsNullOrEmpty(predict)) return old;
        var next = old is not null && claim == old.Claim && predict == old.Predict
            ? old : new SceneTest(claim, predict, _frame);
        var status = test["status"]?.GetValue<string>();
        if (status == "pending") return new(claim, predict, _frame);
        if (status is not ("supported" or "refuted" or "inconclusive") ||
            test["evidence"]?.GetValue<string>().Trim() is not { Length: > 0 } evidence) return next;
        return next with { Status = status, Evidence = evidence, Checked = _frame };
    }

    /// <summary>只有助手确认同物且提交本次观察才合并。旧编号仍能寻址，冲突属性用主记录或本次更新。</summary>
    private void EditObject(List<SceneObject> items, JsonObject edit)
    {
        if (edit["id"]?.GetValue<string>().Trim() is not { Length: > 0 } key) return;
        var old = FindObject(items, key);
        if (edit["remove"]?.GetValue<bool>() == true)
        {
            if (old is not null && items.Remove(old)) _boardEdits.Add(new(_frame, "removed", old));
            return;
        }
        // 未知的系统编号不能在另一任务中被重新创建。
        if (old is null && key.StartsWith('@')) return;
        var name = edit["name"]?.GetValue<string>().Trim();
        var observed = edit["observed"]?.GetValue<string>().Trim();
        var target = edit["target"]?.GetValue<string>().Trim() ?? old?.Target ?? "";
        var avoid = edit["avoid"]?.GetValue<string>().Trim() ?? old?.Avoid ?? "";
        var test = UpdateTest(edit, old?.Test);
        if (string.IsNullOrEmpty(observed)) observed = null;
        if (old is null && observed is null && target.Length == 0 && avoid.Length == 0 && test is null) return;
        var aliases = new HashSet<string>(old?.Aliases ?? [], StringComparer.Ordinal);
        var merged = new HashSet<string>(StringComparer.Ordinal);
        if (edit["mergeFrom"] is JsonArray sources && sources.Count > 0)
        {
            if (old is null || observed is null) return;
            foreach (var source in sources)
            {
                var other = FindObject(items, source?.GetValue<string>().Trim());
                if (other is null) return;
                if (other.Id == old.Id) continue;
                merged.Add(other.Id);
                aliases.Add(other.Id);
                if (other.Name is { } label) aliases.Add(label);
                aliases.UnionWith(other.Aliases ?? []);
            }
        }
        if (string.IsNullOrEmpty(name)) name = old is null ? key : old.Name;
        if (name is not null)
        {
            if (name.StartsWith('@')) return;
            if (FindObject(items, name) is { } conflict && conflict.Id != old?.Id && !merged.Contains(conflict.Id)) return;
            if (old?.Name is { } prior && prior != name) aliases.Add(prior);
            if (old is null && key != name) aliases.Add(key);
            aliases.Remove(name);
        }
        // 观察改变或改写目标后不能沿用旧的达标结论。提交按键不等于满足目标。
        var check = edit["check"]?.GetValue<string>();
        if (check == "unknown") check = null;
        else if (check is not ("met" or "unmet") || observed is null || target.Length == 0)
            check = merged.Count == 0 && target == old?.Target && (observed is null || observed == old?.Observed) ? old?.Check : null;
        var index = (input.BoardHistory?.Count ?? 0) + _boardEdits.Count + 1;
        var id = old?.Id ?? $"@{_frame}.{index}";
        while (old is null && FindObject(items, id) is not null) id = $"@{_frame}.{++index}";
        var updated = new SceneObject(id, observed ?? old?.Observed ?? "", observed is null ? old?.Frame ?? 0 : _frame,
            target, avoid, name, aliases.Count == 0 ? null : aliases.ToArray(), test, check,
            edit["background"]?.GetValue<bool>() ?? old?.Background ?? false);
        if (old is null) items.Add(updated);
        else items[items.IndexOf(old)] = updated;
        items.RemoveAll(o => merged.Contains(o.Id));
        _boardEdits.Add(new(_frame, merged.Count == 0 ? "update" : "merge", updated));
    }

    /// <summary>每个条目独立应用，格式错误不影响其他对象。未提交的观察不会更改工作者快照。</summary>
    private void UpdateBoard(JsonObject data)
    {
        if (data["board"] is not JsonArray changes) return;
        var items = CurrentBoard.ToList();
        foreach (var change in changes.OfType<JsonObject>())
        {
            try { EditObject(items, change); }
            catch (InvalidOperationException) { Log("board_ignored", new { reason = "invalid_field" }); }
        }
        _boardChanges = items.ToArray();
        Log("board", new { objects = _boardChanges });
    }
}
