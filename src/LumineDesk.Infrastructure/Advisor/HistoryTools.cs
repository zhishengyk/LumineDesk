using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>每次观察独立的工具调用上下文。模型只能选取本次授权的历史数据。</summary>
internal sealed class HistoryTools(IAdvisorHistory history)
{
    /// <summary>原生函数协议。精确读取和游标分页使用同一接口。</summary>
    internal static readonly JsonNode Schema = JsonNode.Parse("""
        {"type":"function","function":{"name":"read_history",
         "description":"Read history, newest first. Choose how much, if any. actions = executed batches, 33ms slices with keys, mouse dx/dy and wheel. decisions = Lumine2 text and action status. frames = earlier images. These share ids within the current run. observations = your persisted notes and attempts, separate ids with run and frameId. Times are Unix seconds. Follow nextBefore to read older pages.",
         "parameters":{"type":"object","properties":{
           "kind":{"type":"string","enum":["actions","decisions","observations","frames"]},
           "count":{"type":"integer","minimum":1,"description":"Number requested. Per page up to 96 records or 4 images. More pages via before."},
           "before":{"type":"integer","minimum":1,"description":"Exclusive id bound, omit for newest."},
           "ids":{"type":"array","items":{"type":"integer","minimum":1},"description":"Exact ids instead of before. Count must cover all requested ids."}
         },"required":["kind","count"],"additionalProperties":false}}}
        """)!;

    /// <summary>省略未读取的列，历史图像只进入图像字段。</summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>每次评估的总输入预算，避免重复传输造成请求膨胀。</summary>
    private int _characters = 64000, _bytes = 2 * 1024 * 1024;
    /// <summary>模型主动读取成功的页数。</summary>
    public int Reads { get; private set; }
    /// <summary>当前评估是否还有工具调用空间。</summary>
    public bool Available => _characters > 512 && _bytes > 0;

    /// <summary>构造一条图像内容，无需解码、缩放或重新压缩。</summary>
    internal static object Image(byte[] jpeg) =>
        new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg) } };

    /// <summary>把用户指定模型此前选好的记录放在本次当前画面之前。</summary>
    internal void Prefetch(IEnumerable<HistoryRead> requests, List<object> content)
    {
        foreach (var item in requests.Take(8))
        {
            if (item is null) continue;
            var images = new List<object>();
            var text = Read(item, images);
            content.Add(new { type = "text", text });
            content.AddRange(images);
        }
    }

    /// <summary>仅回放合法的函数调用字段，绝不转发上游额外的消息或私有元数据。</summary>
    internal void Respond(JsonArray calls, List<object> messages)
    {
        if (calls.Count is 0 or > 8) throw new JsonException("Invalid call count");
        var requests = calls.Select(c =>
        {
            var id = c?["id"]?.GetValue<string>();
            var fn = c?["function"];
            var name = fn?["name"]?.GetValue<string>();
            var arguments = fn?["arguments"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id) || id.Length > 256 || name != "read_history" ||
                string.IsNullOrEmpty(arguments) || arguments.Length > 4096) throw new JsonException("Invalid history call");
            return new { id, type = "function", function = new { name, arguments } };
        }).ToArray();
        messages.Add(new { role = "assistant", content = "", tool_calls = requests });
        var images = new List<object>();
        foreach (var call in requests)
        {
            var content = "Invalid arguments. Use kind, count and optional before or ids.";
            try
            {
                if (JsonSerializer.Deserialize<HistoryRead>(call.function.arguments, Json) is { } request)
                    content = Read(request, images);
            }
            catch (JsonException) { /* 返回参数说明，允许模型自行调整。 */ }
            messages.Add(new { role = "tool", tool_call_id = call.id, content });
        }

        // 工具消息只用文本，兼容不支持多模态工具返回值的网关。
        if (images.Count > 0) messages.Add(new { role = "user", content = images });
    }

    /// <summary>按请求取页，预算不足时明确告知模型，可改用更小的页。</summary>
    private string Read(HistoryRead request, List<object> images)
    {
        HistoryPage page;
        try { page = history.Read(request); }
        catch (ArgumentException) { return "Invalid history range or kind."; }
        var frames = page.Frames ?? [];
        var body = JsonSerializer.Serialize(new
        {
            page.Kind, page.NextBefore, page.Missing, page.Actions, page.Decisions, page.Observations,
            frames = page.Frames?.Select(f => new { f.Id, f.At }),
        }, Json);
        var size = frames.Sum(f => (long)f.Jpeg.Length);
        if (body.Length > _characters || size > _bytes)
            return $"Page exceeds remaining budget ({_characters} chars, {_bytes} image bytes). Request fewer or resume next observation.";

        _characters -= body.Length;
        _bytes -= (int)size;
        foreach (var f in frames)
        {
            images.Add(new { type = "text", text = $"Historical frame id={f.Id}, not the current frame." });
            images.Add(Image(f.Jpeg));
        }
        Reads++;
        return body;
    }
}
