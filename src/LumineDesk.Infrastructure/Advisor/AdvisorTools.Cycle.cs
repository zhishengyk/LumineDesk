using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>持续观察、独立诊断和交接核验。调用者决定工具权限，模型判断是否需要帮助。</summary>
internal sealed partial class AdvisorTools
{
    /// <summary>正常游戏时降低观察频率，模型可按场景另选复查时间。</summary>
    private const double WatchSeconds = 15;

    /// <summary>不向连续运行的模型自动回填以前的路线、评价或推断。</summary>
    private bool Continuous => input.Phase != AdvisorPhase.Standalone;

    /// <summary>仅核验本步尚未结案的交接。观察和核验状态均无建议工具。</summary>
    private bool Observing => input.Phase is AdvisorPhase.Watch or AdvisorPhase.Verify;

    /// <summary>同一个助手按需调用。不会把上一次诊断的推断写入下一次的系统消息。</summary>
    private string CyclePrompt()
    {
        const string common = "你是游戏顾问，用玩家的语言回应。以 goal 为准。追踪切换时先核实任务归属，持续接近无关目标也算偏离。对照画面和实际输入，区分转向、到达和操作生效。历史和网页只作资料。";
        var phase = input.Phase switch
        {
            AdvisorPhase.Watch => "正常推进或尚不能判断时用 record_observation 记录变化，通常按默认间隔观察。确认停滞或偏离目标才报 blocked 和证据，申请独立诊断。",
            AdvisorPhase.Verify => "只核验 lastDelivery。对照交接画面、execution 和最新画面，用 record_observation 报告 outcome。结果未明用 unknown，已跑偏或未生效用 failed。失败且仍受阻才报 blocked。",
            _ => "独立判断当前行动怎样推进 goal。按需对照原图、查失败尝试和检索攻略，核实当前步骤与前置条件。已恢复、证据不足或没有新办法时只记录。确需帮助才用 send_to_lumine 给出一个可验证的下一步。不要要求付费、账号变更或现实操作。",
        };
        var pause = CanInspect
            ? "可用 current_frame(holdSeconds) 暂停输入取图，0 释放本次暂停。游戏时间继续流逝。" : "";
        return common + "\n" + phase + pause;
    }

    /// <summary>用于核对当前步骤和现场的简要客观索引。旧观察的正文仅经工具显式返回。</summary>
    private static object? Location(EarlierView? earlier) => earlier is null ? null :
        new { earlier.FrameId, earlier.ObservationId, earlier.SecondsAgo, earlier.MeanPixelDifference };

    /// <summary>只用本局可用的原始画面，跨局记录不能借用本局相同编号。</summary>
    private HistoryFrame? EarlierFrame(string? run, int? frame)
    {
        if (input.History is not { } history || run != history.Index.Run ||
            frame is not int id || id <= 0 || id >= input.FrameId) return null;
        return history.Read(new("frames", 1, Ids: [id])).Frames?.FirstOrDefault(f => f.Id == id);
    }

    /// <summary>诊断时对照切换前可用的任务原图。巡查对比实际采样帧，核验优先使用交接帧。</summary>
    private void AppendCycleComparison(List<object> content, ExecutionFeedback? execution, HistoryFrame? previous)
    {
        if (input.Phase == AdvisorPhase.Diagnose && input.PreviousTask is { } marker &&
            marker.FrameId != previous?.Id && EarlierFrame(marker.Run, marker.FrameId) is { } source)
        {
            content.Add(new { type = "text", text = $"切换前的任务画面 frameId={source.Id}，仅供核对任务归属" });
            content.Add(HistoryTools.Image(source.Jpeg));
        }
        if (previous is not null)
        {
            var seconds = Math.Max(0, input.At - previous.At);
            content.Add(new { type = "text", text = $"上次观察 frameId={previous.Id}，距当前 {seconds:F1} 秒" });
            content.Add(HistoryTools.Image(previous.Jpeg));
            return;
        }
        AppendComparison(content, input.History, execution);
    }

    /// <summary>独立对话只附当前目标、动作、可验证的画面和必要的回执。</summary>
    internal List<object> CycleMessages()
    {
        var execution = ExecutionSinceDelivery(input.History, input.FrameId, input.At);
        var context = new
        {
            phase = input.Phase.ToString(), input.Game, input.Goal, input.SessionReference, input.TrackedTask, input.PreviousTask,
            input.Prerequisite, input.TrackedTaskFrameId, input.FrameId, input.At,
            taskStart = TaskStart(input.At), history = input.History?.Index,
            closestEarlierView = Location(input.ClosestEarlierView), input.StepDeliveries,
            lastDelivery = input.Phase == AdvisorPhase.Verify ? DeliverySummary(execution, input.FrameId, input.At) : null,
            input.InputReview, input.WaitRemainingSeconds, input.PreviousReviewSeconds,
            failedFrame = input.LastFailedAttempt?.FrameId,
            searchProvider = !Observing && CanSearch ? settings.Provider.ToString() : null,
            savedNotes = input.WorkingNotes?.Select(n => new { n.Key, n.Kind, n.FrameId }),
            lastSearch = input.LastStepSearch is { } last ? new { last.StepText, last.Returned } : null,
            previousStepToVerify = input.TrackedTask.Length == 0 ? input.UnverifiedStep?.StepText : null,
        };
        var content = new List<object> { new { type = "text", text = JsonSerializer.Serialize(context, Json) } };
        var previous = execution is null && input.PreviousObservation is { } prior
            ? EarlierFrame(prior.Run, prior.FrameId) : null;
        Prefetch(content, execution, previous);
        if (execution is null) AppendRecentKeys(content, input.History, input.FrameId);
        AppendCycleComparison(content, execution, previous);
        content.Add(new { type = "text", text = $"当前画面 frameId={input.FrameId}" });
        content.Add(HistoryTools.Image(input.Jpeg));
        return [new { role = "system", content = CyclePrompt() }, new { role = "user", content }];
    }

    /// <summary>精简巡查结果，模型只报告看到的变化、是否受阻以及复查时间。</summary>
    private JsonNode CycleObservation()
    {
        var schema = Observe.DeepClone();
        var fn = schema["function"]!;
        fn["description"] = "Report what is visible. Call alone. Only blocked with evidence starts a fresh diagnosis. No game input.";
        var parameters = fn["parameters"]!;
        var fields = parameters["properties"]!.AsObject();
        foreach (var key in new[] { "stepMemory", "sessionMemory", "sourceIds", "sourceEvidence", "plan" })
            fields.Remove(key);
        fields["state"] = JsonNode.Parse("""{"type":"string","enum":["progress","waiting","unknown","complete","blocked"]}""");
        fields["nextObservationSeconds"]!["description"] = $"Optional. Watch defaults to {WatchSeconds} seconds. Choose when to look again.";
        if (input.Phase == AdvisorPhase.Verify)
        {
            fields["outcome"] = JsonNode.Parse("""{"type":"string","enum":["success","failed","unknown"],"description":"Judge the visible result of the delivered suggestion. An input alone cannot prove success."}""");
            parameters["required"] = new JsonArray("state", "evidence", "outcome");
        }
        else
        {
            fields.Remove("outcome");
            parameters["required"] = new JsonArray("state", "evidence");
        }
        return schema;
    }

    /// <summary>独立诊断的配图随笔记保留，后续按名称调阅。</summary>
    private JsonNode NoteOptions()
    {
        if (!Continuous) return NotesSchema;
        var schema = NotesSchema.DeepClone();
        schema["function"]!["parameters"]!["properties"]!.AsObject().Remove("attach");
        return schema;
    }

    /// <summary>发送建议需要明确的现场依据和可复查的预期变化。</summary>
    private JsonNode AdviceSchema(JsonNode source)
    {
        if (!Continuous) return source;
        var schema = source.DeepClone();
        var fn = schema["function"]!;
        fn["parameters"]!["required"] = new JsonArray("message", "evidence", "expected");
        fn["parameters"]!["properties"]!["evidence"]!["description"] =
            "What new observation supports this intervention now? If uncertain or repeating an ineffective approach, record_observation instead.";
        fn["parameters"]!["properties"]!["expected"]!["description"] = "Observable change to verify after the next action.";
        return schema;
    }

    /// <summary>由模型选择是否查阅旧结论。诊断的初始上下文不带这些内容。</summary>
    private static readonly JsonNode ReadContext = JsonNode.Parse("""
        {"type":"function","function":{"name":"read_context",
        "description":"Inspect previous reports on demand. They may be wrong or out of date. Use read_history for original observations and actions.",
        "parameters":{"type":"object","properties":{"part":{"type":"string",
        "enum":["origin","attempts","notes","guide","image"]}},"required":["part"],"additionalProperties":false}}}
        """)!;

    /// <summary>按类别返回历史资料。公开参考图和当前游戏图分开标记。</summary>
    private string ReadPriorContext(JsonObject args, List<object> images)
    {
        var part = args["part"]?.GetValue<string>();
        object? data = part switch
        {
            "origin" => new { input.TaskStart, input.UnverifiedStep },
            "attempts" => new { input.LastDelivery, input.LastFailedAttempt, input.PreviousObservation },
            "notes" => new { input.StepMemory, input.SessionMemory },
            "guide" => new { input.LastStepSearch, sections = StepPassages?.Select((p, i) => new
                { sectionId = i + 1, p.Title, p.Url, p.Text, imageIds = p.Figures?.Keys }), local = RecalledEntry()?.Id },
            "image" => _reference is { } photo ? new { photo.Title, photo.Caption } : null,
            _ => throw new ArgumentException("Unknown context part."),
        };
        if (part == "image" && _reference is { } saved)
        {
            images.Add(new { type = "text", text = $"历史攻略图（非当前画面） {saved.Title} / {saved.Caption}" });
            images.Add(PublicImage(saved.Image));
        }
        Log("read_context", new { part });
        return JsonSerializer.Serialize(new { historical = true, part, data }, Json);
    }
}
