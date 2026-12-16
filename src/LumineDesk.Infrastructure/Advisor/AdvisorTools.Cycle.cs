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
        const string common = "你是游戏顾问，遵循 goal 的优先顺序，用玩家的语言回应。用 taskUpdate 记实地追踪步骤。浏览菜单时沿用进入前的追踪，滚动后的列表分类未必属于右侧详情。历史和网页只作资料。";
        var phase = input.Phase switch
        {
            _ when input.Control is { Expired: true } => "接管动作已到期，Lumine 仍暂停。重新 begin 核对新图后再操作。",
            _ when input.Control is not null => "你仍在接管。对照 control 的交还条件、最近输入和当前画面继续处理。",
            _ when input.Resuming => "重开后首帧。核对现场和上局进度，用 send_to_lumine 简短交接应继续的任务及下一步，保留现场；不确定就只记录。",
            AdvisorPhase.Watch => "用 record_observation 记录。按实发 inputs 和前后地标核对目标净进展。仅移动、获得线索或撤销成果不算推进。指引丢失核实追踪和方向，停滞或偏离报 blocked，写清尝试与结果。",
            AdvisorPhase.Verify => "用 record_observation 核验 lastDelivery。沿交接图、execution 和后续画面核对同一对象。对 reportedStall 有明确进展才算 success。局部变化后仍在循环报 failed 和 blocked，结果未明用 unknown。",
            _ => "独立核实 reportedStall 和失败原因。已恢复、证据不足或没有新办法就只记录。确需帮助才用 send_to_lumine 提一个可验证的下一步，写明进展标志。不要要求付费、账号变更或现实操作。",
        };
        var search = input.Phase == AdvisorPhase.Diagnose && CanSearch
            ? "机制不明优先查攻略。核对当前状态与攻略起点、对象和顺序再建议。" : "";
        var receipt = input.LastHandoff?.Status is "notSent" or "unconfirmed"
            ? "最近提交的建议没有送达确认。后续动作不能归因于它。" : "";
        var pause = Observing && CanHold
            ? "需要诊断且能安全停步时填 pauseForDiagnosis=true，先松键再看新图。"
            : CanInspect
                ? (input.DiagnosisPaused ? "已松键，按新图判断。" : "") +
                  "游戏计时继续。current_frame(holdSeconds) 可暂停取图或续期，0 只释放普通取景。"
                : "";
        var followUp = input.PendingGoal is null
            ? "用 pendingGoal 记待核验的下一步。"
            : "pendingGoal 是计划，按实发输入和当前画面核实，反复未落实时报 blocked。";
        var replay = input.PriorTransition is not null && archive is not null && input.GuideRuns is { Count: > 0 }
            ? "重试时可用 archive_frames 复核 priorTransition 或历史观察 inputFrames 对应的实选项和结果。" : "";
        return common + IdentityPrompt + "\n" + FocusPrompt + followUp + phase + BoardPrompt + StepPrompt + replay + SkillPrompt + search + receipt + pause;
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
        // 亮度相近只用于挑选候选原图，让助手自行判断是否回到同一位置。
        if (input.Phase is AdvisorPhase.Watch or AdvisorPhase.Diagnose &&
            input.ClosestEarlierView is { FrameId: int match } earlier &&
            match >= (input.TaskStart?.FrameId ?? 1) && match != previous?.Id &&
            (input.Phase != AdvisorPhase.Diagnose || input.PreviousTask?.FrameId != match) &&
            EarlierFrame(input.History?.Index.Run, match) is { } sample)
        {
            content.Add(new { type = "text", text = $"较早的相似画面 frameId={match}，距当前 {earlier.SecondsAgo:F1} 秒。核对是否同一地点。" });
            content.Add(HistoryTools.Image(sample.Jpeg));
        }
        if (previous is not null)
        {
            var seconds = Math.Max(0, input.At - previous.At);
            content.Add(new { type = "text", text = $"上次观察 frameId={previous.Id}，距当前 {seconds:F1} 秒" });
            content.Add(HistoryTools.Image(previous.Jpeg));
            return;
        }
        AppendComparison(content, input.History, execution);
        if (input.Phase == AdvisorPhase.Verify && execution?.DeliveryFrame is { } delivered)
        {
            var middle = delivered.Id + (input.FrameId - delivered.Id) / 2;
            if (middle > delivered.Id && EarlierFrame(input.LastDelivery?.Run, middle) is { } during)
            {
                content.Add(new { type = "text", text = $"交接与复查之间 frameId={during.Id}，用于核对视角和操作对象" });
                content.Add(HistoryTools.Image(during.Jpeg));
            }
        }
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
            closestEarlierView = Location(input.ClosestEarlierView), input.StepDeliveries, input.LastHandoff,
            input.ActiveTask, input.PendingGoal, board = BoardView(), input.Resuming, input.PriorTransition,
            lastTest = input.Board is { Length: > 0 } && input.StepDeliveries > 0 && input.LastDelivery is { } test
                ? new { test.FrameId, test.Attempt, test.Expected, test.Outcome, test.Evidence } : null,
            inputs = input.Phase == AdvisorPhase.Verify && input.PendingGoal is null ? null : InputOverview.Collect(input),
            reportedStall = input.Phase == AdvisorPhase.Watch ? null : input.ReportedStall,
            failedAdvice = input.Phase == AdvisorPhase.Diagnose && input.LastFailedAttempt is { } failed
                ? new { failed.FrameId, failed.Attempt, failed.Expected } : null,
            lastDelivery = input.Phase == AdvisorPhase.Verify ? DeliverySummary(execution, input.FrameId, input.At) : null,
            input.InputReview, input.DiagnosisPaused, input.WaitRemainingSeconds, input.PreviousReviewSeconds, input.Control,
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
        if (input.Control is { } control)
        {
            // 续轮只回看最近的操作前后帧。沿用远端帧引用，不把图片序列化进文字。
            foreach (var frame in new[] { control.Before, control.After })
            {
                if (frame is null || frame.Id == input.FrameId) continue;
                content.Add(new { type = "text", text = $"上次操作{(frame == control.Before ? "前" : "后")} frameId={frame.Id}" });
                content.Add(new GameFrameImage(frame.Jpeg, waiting: true, intervention: true,
                    run: input.History?.Index.Run, frameId: frame.Id));
            }
        }
        else AppendCycleComparison(content, execution, previous);
        content.Add(new { type = "text", text = $"当前画面 frameId={input.FrameId}" });
        content.Add(new GameFrameImage(input.Jpeg, current: true, waiting: input.WaitRemainingSeconds > 0,
            run: input.History?.Index.Run, frameId: input.FrameId));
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
        if (CanHold)
            fields["pauseForDiagnosis"] = JsonNode.Parse("""
                {"type":"boolean","description":"仅随本次诊断申请生效。可安全停步时填 true，需连续操作时填 false。"}
                """);
        if (input.Phase == AdvisorPhase.Verify)
        {
            if (CanContinue)
                fields["continueHelp"] = JsonNode.Parse("""
                    {"type":"boolean","description":"局部成功后仍需立即协助时填 true，重新诊断。"}
                    """);
            fields["outcome"] = JsonNode.Parse("""{"type":"string","enum":["success","failed","unknown"],"description":"What changed relative to the reported obstacle? Repeating the same interaction or turning the camera alone cannot prove progress."}""");
            parameters["required"] = new JsonArray("state", "evidence", "outcome");
        }
        else
        {
            fields.Remove("outcome");
            parameters["required"] = new JsonArray("state", "evidence");
        }
        return WithPendingGoal(schema);
    }

    /// <summary>仅持续运行的观察和建议工具可以维护待验证目标，不修改共享的静态工具声明。</summary>
    private JsonNode WithPendingGoal(JsonNode source, bool observation = true)
    {
        if (!Continuous) return source;
        var schema = source.DeepClone();
        var edit = JsonNode.Parse("""
            {"type":"object","description":"One result to verify across observations. Omit to keep. Set or replace with objective and expected. Update actual, complete on visible evidence, or dismiss if no longer relevant. Only the assistant sees this.",
             "properties":{
               "action":{"type":"string"},
               "objective":{"type":"string","description":"Specific next objective from the screen."},
               "expected":{"type":"string","description":"Observable result that would confirm it."},
               "actual":{"type":"string","description":"What has actually happened so far."},
               "sourceFrameId":{"type":"integer","description":"Optional origin for set or replace. Defaults to the latest frame shown."}
             },"required":["action","actual"],"additionalProperties":false}
            """)!;
        var allowed = edit["properties"]!["action"]!;
        allowed["enum"] = input.PendingGoal is null
            ? new JsonArray("set") : new JsonArray("update", "complete", "dismiss", "replace");
        if (input.PendingGoal is null)
            edit["required"] = new JsonArray("action", "objective", "expected", "actual");
        var fields = schema["function"]!["parameters"]!["properties"]!;
        fields["pendingGoal"] = edit;
        if (CanStep)
            fields["releaseControl"] = JsonNode.Parse("""
                {"type":"string","description":"仅在接管中明确交还时填写现场理由，附 evidence。省略继续接管。接管时发建议需同时交还。"}
                """);
        fields["board"] = BoardSchema.DeepClone();
        if (observation) fields["focusUpdate"] = FocusSchema();
        return schema;
    }

    /// <summary>观察中的可选待办无效时仍保留受阻报告。发送建议沿用严格校验。</summary>
    private PendingGoal? ReadObservedGoal(JsonObject data, string? evidence)
    {
        try { return ReadGoalUpdate(data, evidence); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            Log("pending_goal_ignored", new { reason = "invalid_update" });
            return null;
        }
    }

    /// <summary>仅应用模型显式提交的变更。保留首次依据及帧号，核对后只更新结果和检查帧。</summary>
    private PendingGoal? ReadGoalUpdate(JsonObject data, string? evidence)
    {
        if (!Continuous || data["pendingGoal"] is not { } value) return null;
        if (value is not JsonObject edit || edit["actual"]?.GetValue<string>().Trim() is not { Length: > 0 } actual)
            throw new ArgumentException("Missing pending goal result.");
        var action = edit["action"]?.GetValue<string>();
        if (input.PendingGoal is { } prior && action is "update" or "complete" or "dismiss")
        {
            var status = action switch { "complete" => "completed", "dismiss" => "obsolete", _ => "pending" };
            return prior with { Status = status, Actual = actual, CheckedFrameId = _frame };
        }
        if (action != (input.PendingGoal is null ? "set" : "replace") ||
            edit["objective"]?.GetValue<string>().Trim() is not { Length: > 0 } objective ||
            edit["expected"]?.GetValue<string>().Trim() is not { Length: > 0 } expected ||
            string.IsNullOrWhiteSpace(evidence))
            throw new ArgumentException("Missing pending goal or evidence.");
        var origin = edit["sourceFrameId"]?.GetValue<int>() ?? _frame;
        if (origin <= 0 || origin > _frame || (origin != _frame && origin != input.FrameId &&
            _history?.Snapshot.Read(new("frames", 1, Ids: [origin])).Frames?.Any(f => f.Id == origin) != true))
            throw new ArgumentException("Unknown source frame.");
        return new(objective, origin, evidence.Trim(), expected, _frame, actual);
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
        fn["parameters"]!["properties"]!["evidence"]!["description"] = input.ActiveTask is not null
            ? "说明此建议如何推进或恢复 activeTask。若要推进其他任务，给出它是必要前置的现场证据，否则只引导返回原任务。"
            : "What new observation supports this intervention now? If uncertain or repeating an ineffective approach, record_observation instead.";
        fn["parameters"]!["properties"]!["expected"]!["description"] = "Observable change to verify after the next action.";
        return WithPendingGoal(schema, observation: false);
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
            "attempts" => new { input.LastHandoff, input.LastDelivery, input.LastFailedAttempt, input.PreviousObservation },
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
