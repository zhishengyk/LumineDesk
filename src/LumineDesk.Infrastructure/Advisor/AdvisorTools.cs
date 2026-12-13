using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>一次观察持有一套授权接口，搜索结果编号只在该轮内有效。</summary>
internal sealed class AdvisorTools(SupervisorSettings settings, AdvisorInput input)
{
    /// <summary>当前画面对应的只读历史。</summary>
    private HistoryTools? _history = input.History is null ? null : new(input.History);
    /// <summary>更换快照前已经读取的历史页数。</summary>
    private int _priorReads;
    /// <summary>本轮检索返回的来源，模型只按编号选择网页。</summary>
    private readonly List<GuideSource> _sources = [];
    /// <summary>实际发起的搜索及正文请求次数。</summary>
    private int _webCalls;
    /// <summary>历史、模型输出和网页在输入中作为普通数据。</summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>模型自行决定是否以及如何检索。未指定数量时使用提供商默认值。</summary>
    private static readonly JsonNode Search = JsonNode.Parse("""
        {"type":"function","function":{"name":"web_search",
        "description":"Search public game guides. Select the result count or omit it for the provider default. Results include source IDs and provider text. Use only public game terms; never include private data, credentials, player identifiers, chat or URLs.",
        "parameters":{"type":"object","properties":{
          "query":{"type":"string"},"count":{"type":"integer","minimum":1},
          "objective":{"type":"string","description":"Optional search objective."},
          "page":{"type":"integer","minimum":1,"description":"Starting page for custom JSON search only."},
          "depth":{"type":"integer","minimum":1,"maximum":5,"description":"FreeResearch plugin research depth, if a research pass is desired."}
        },"required":["query"],"additionalProperties":false}}}
        """)!;

    /// <summary>只允许读取本轮 FreeResearch 检索到的来源，偏移和长度由模型给出。</summary>
    private static readonly JsonNode Fetch = JsonNode.Parse("""
        {"type":"function","function":{"name":"web_fetch",
        "description":"Read a page from this turn's FreeResearch results marked fetchable. Use offset to continue reading. Omit maxCharacters for provider default.",
        "parameters":{"type":"object","properties":{
          "sourceId":{"type":"integer","minimum":1},"offset":{"type":"integer","minimum":0},
          "maxCharacters":{"type":"integer","minimum":1}
        },"required":["sourceId"],"additionalProperties":false}}}
        """)!;

    /// <summary>获取新画面时也更新可访问的历史范围和场景校验依据。</summary>
    private static readonly JsonNode Refresh = JsonNode.Parse("""
        {"type":"function","function":{"name":"current_frame",
        "description":"Get a fresh game screenshot and updated history index without ending this turn.",
        "parameters":{"type":"object","properties":{},"additionalProperties":false}}}
        """)!;

    /// <summary>显式提交模型自己编写的游戏内消息，结束本轮观察。</summary>
    private static readonly JsonNode Send = JsonNode.Parse("""
        {"type":"function","function":{"name":"send_to_lumine",
        "description":"Finish this turn and submit your own in-game message to Lumine2 after the image. Call alone. No other answer or tool automatically sends guidance. Delivery depends on the current scene and service capability.",
        "parameters":{"type":"object","properties":{
          "message":{"type":"string","minLength":1},"replan":{"type":"boolean","description":"Request immediate replanning if supported. Default true."},
          "expected":{"type":"string"},"state":{"type":"string"},"objective":{"type":"string"},
          "taskUpdate":{"type":"object","description":"Only for confirmed changes to the tracked task. Omit to keep it.",
            "properties":{"task":{"type":"string","description":"Exact task, step and destination. Empty to clear on completion."},
            "reason":{"type":"string","description":"Evidence for the change."}},
            "required":["task","reason"],"additionalProperties":false},
          "evidence":{"type":"string"},"plan":{"type":"string"},"outcome":{"type":"string"},
          "nextRead":{"type":"array","items":{"type":"object"}},"nextObservationSeconds":{"type":"number","minimum":0}
        },"required":["message"],"additionalProperties":false}}}
        """)!;

    /// <summary>联网提示、服务信息和工具声明共用同一可用条件。</summary>
    public bool CanSearch => settings.Enabled && settings.SearchEnabled && input.Search is not null;

    /// <summary>选项关闭时不提供联网工具，调用分发也复用此白名单。</summary>
    public IEnumerable<JsonNode> Schemas()
    {
        if (_history is not null) yield return HistoryTools.Schema;
        if (input.Refresh is not null) yield return Refresh;
        if (CanSearch)
        {
            yield return Search;
            if (settings.Provider != SearchProvider.Custom) yield return Fetch;
        }
        yield return Send;
    }

    /// <summary>只执行上一次明确要求的预读。</summary>
    public void Prefetch(List<object> content) => _history?.Prefetch(input.Prefetch ?? [], content);

    /// <summary>允许模型自行决定下一次唤醒时间和预读。</summary>
    private sealed record Report(string? Message, string? State, string? Objective, string? Evidence,
        string? Plan, string? Expected, string? Outcome, bool? Replan, HistoryRead[]? NextRead,
        double? NextObservationSeconds, TaskUpdate? TaskUpdate);

    /// <summary>只有 send_to_lumine 产生可交接消息，普通 JSON 中出现 message 或 hint 也不会发送。</summary>
    public Assessment Finish(JsonObject data, bool send = false)
    {
        var value = data.Deserialize<Report>(Json) ?? throw new JsonException("Missing report");
        var text = send ? value.Message?.Trim() ?? "" : "";
        if (send && (text.Length == 0 || text.Contains("<|") || text.Contains("|>") ||
            text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))))
            throw new ArgumentException("Invalid in-game message");
        var state = value.State is "blocked" or "complete" or "progress" or "waiting" ? value.State : "unknown";
        var outcome = value.Outcome is "success" or "failed" ? value.Outcome : "unknown";
        return new(state, value.Objective ?? "", value.Evidence ?? "", value.Plan ?? "", text,
            value.Expected ?? "", outcome, value.NextRead, _priorReads + (_history?.Reads ?? 0),
            value.Replan ?? true, _sources.ToArray(), _webCalls, value.NextObservationSeconds,
            value.TaskUpdate is { Task: not null } update && !string.IsNullOrWhiteSpace(update.Reason) ? update : null);
    }

    /// <summary>保留每个工具消息的 ID，供同一模型继续调阅、查询或选择是否提交建议。</summary>
    public async Task<Assessment?> RespondAsync(JsonArray calls, List<object> messages, CancellationToken token)
    {
        var allowed = Schemas().Select(tool => tool["function"]!["name"]!.GetValue<string>()).ToHashSet();
        var requests = calls.Select(call =>
        {
            var id = call?["id"]?.GetValue<string>();
            var name = call?["function"]?["name"]?.GetValue<string>();
            var arguments = call?["function"]?["arguments"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id) || name is null || !allowed.Contains(name) || arguments is null)
                throw new JsonException("Unknown tool");
            return new { id, type = "function", function = new { name, arguments } };
        }).ToArray();
        messages.Add(new { role = "assistant", content = "", tool_calls = requests });
        var images = new List<object>();
        foreach (var call in requests)
        {
            token.ThrowIfCancellationRequested();
            string content;
            try
            {
                var args = JsonNode.Parse(call.function.arguments) as JsonObject ?? throw new JsonException();
                if (call.function.name == "send_to_lumine")
                {
                    if (requests.Length == 1) return Finish(args, true);
                    content = "Not sent. Review the tool results and call send_to_lumine separately if desired.";
                }
                else content = await InvokeAsync(call.function.name, args, images, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is JsonException or
                ArgumentException or InvalidOperationException or HttpRequestException or NotSupportedException or TaskCanceledException)
            {
                content = "Tool failed. Check the arguments or provider availability. No message was sent.";
            }
            token.ThrowIfCancellationRequested();
            messages.Add(new { role = "tool", tool_call_id = call.id, content });
        }

        if (images.Count > 0) messages.Add(new { role = "user", content = images });
        return null;
    }

    /// <summary>只将公开检索参数或已存结果传给外部服务，所有工具结果回到当前对话。</summary>
    private async Task<string> InvokeAsync(string name, JsonObject args, List<object> images, CancellationToken token)
    {
        switch (name)
        {
            case "read_history":
                return _history!.Read(args.Deserialize<HistoryRead>(Json) ?? throw new JsonException(), images);
            case "current_frame":
                var view = await input.Refresh!(token).ConfigureAwait(false);
                _priorReads += _history?.Reads ?? 0;
                _history = new(view.History);
                images.Add(new { type = "text", text = $"Current frame ID {view.FrameId}:" });
                images.Add(HistoryTools.Image(view.Jpeg));
                return JsonSerializer.Serialize(new { view.FrameId, view.At, history = view.History.Index }, Json);
            case "web_search":
                var request = args.Deserialize<GuideRequest>(Json) ?? throw new JsonException();
                if (!GuideSearch.IsPublicQuery(request)) return "Only public game search terms and positive counts are accepted.";
                _webCalls++;
                var hits = await input.Search!.FindAsync(settings, request, token).ConfigureAwait(false);
                var start = _sources.Count;
                _sources.AddRange(hits);
                return JsonSerializer.Serialize(new
                {
                    returned = hits.Length,
                    results = hits.Select((s, index) => new { sourceId = start + index + 1, s.Title, s.Url, s.Snippet, s.Via, fetchable = s.Via == "FreeResearch" }),
                }, Json);
            case "web_fetch":
                var sourceId = args["sourceId"]?.GetValue<int>() ?? 0;
                if (sourceId <= 0 || sourceId > _sources.Count) return "Unknown sourceId. Use a result from this turn.";
                if (_sources[sourceId - 1].Via != "FreeResearch") return "Page reading is not available for this provider.";
                var offset = args["offset"]?.GetValue<int>() ?? 0;
                var length = args["maxCharacters"]?.GetValue<int>();
                _webCalls++;
                var body = await input.Search!.FetchAsync(settings, _sources[sourceId - 1], offset, length, token)
                    .ConfigureAwait(false);
                return JsonSerializer.Serialize(new { sourceId, offset, body }, Json);
            default:
                throw new JsonException("Unknown tool");
        }
    }
}
