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
         "description":"Read history, newest first. Choose how much. actions = executed batches, 33ms slices with keys, mouse dx/dy and wheel. interruptedFromPrevious lists holds released between batches. decisions = Lumine2 text and action status. frames = earlier images. These share ids within the current run. observations = saved notes and attempts with separate ids, run and frameId. task_changes = changes to the tracked task or prerequisite, including past runs. Times are Unix seconds. Follow nextBefore for older pages.",
         "parameters":{"type":"object","properties":{
           "kind":{"type":"string","enum":["actions","decisions","observations","frames","task_changes","interactions"]},
           "find":{"type":"string","description":"For observations only. Look up a landmark, action or step in saved notes across runs for this goal. Literal substring, case insensitive."},
           "outcome":{"type":"string","description":"For observations only. Match the recorded result, e.g. success or failed. Combine with find to check earlier routes against the current view."},
           "key":{"type":"string","description":"For interactions use a key, mouse button, WheelUp or WheelDown. actionId to lastActionId spans a press across retained batches. heldSlices counts actual 33ms slices with the key down. Times are batch boundaries. Absent finishedAt means the end is unknown. wheelClicks counts ticks per batch."},
           "afterSeconds":{"type":"number","minimum":0,"description":"For interactions, select the first available contiguous frame this many seconds after the last batch of the press. Default 0. Does not wait or control the game."},
           "count":{"type":"integer","minimum":1,"description":"Number requested. Use before for older pages."},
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

    /// <summary>为经验引用核对当前画面的观察和实发批次，刷新后随历史一起更换。</summary>
    internal IAdvisorHistory Snapshot => history;

    /// <summary>模型主动读取成功的页数。</summary>
    public int Reads { get; private set; }

    /// <summary>构造一条图像内容，无需解码、缩放或重新压缩。</summary>
    internal static object Image(byte[] jpeg) =>
        new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg) } };

    /// <summary>把用户指定模型此前选好的记录放在本次当前画面之前。</summary>
    internal void Prefetch(IEnumerable<HistoryRead> requests, List<object> content)
    {
        foreach (var item in requests)
        {
            if (item is null) continue;
            var images = new List<object>();
            var text = Read(item, images, out _);
            content.Add(new { type = "text", text });
            content.AddRange(images);
        }
    }

    /// <summary>根据模型指定的范围读取，不改写条数或截断内容。</summary>
    internal string Read(HistoryRead request, List<object> images, out HistoryPage? page)
    {
        page = null;
        try { page = history.Read(request); }
        catch (ArgumentException) { return "Invalid history range or kind. Use find and outcome only with observations."; }
        var frames = page.Frames ?? [];
        var body = JsonSerializer.Serialize(new
        {
            page.Kind, page.NextBefore, page.Missing, page.Actions, page.Decisions, page.Observations, page.Interactions,
            frames = page.Frames?.Select(f => new { f.Id, f.At }),
        }, Json);
        // 多次交互可以共用同一帧。图片只发送一次，每张图旁列出它对应的全部操作及先后关系。
        var roles = page.Interactions?.SelectMany(row =>
        {
            var action = row.WheelClicks is { } clicks ? $"{row.Key} 滚动 {clicks} 格" : $"按下 {row.Key}";
            return new[]
            {
                (Id: row.BeforeFrameId, Text: $"操作 {row.ActionId} {action} 前"),
                (Id: row.AfterFrameId, Text: $"操作 {row.ActionId} {action} 后"),
            };
        }).ToLookup(item => item.Id, item => item.Text);
        foreach (var f in frames)
        {
            var caption = roles is null ? "" : " " + string.Join("，", roles[f.Id]);
            images.Add(new { type = "text", text = $"Historical frame id={f.Id}, not the current frame." + caption });
            images.Add(Image(f.Jpeg));
        }
        Reads++;
        return body;
    }
}
