using System.Text.Json.Nodes;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>助手自主管理当前任务线。记录实际追踪与确认任务归属是两个独立动作。</summary>
internal sealed partial class AdvisorTools
{
    /// <summary>仅提示当前需要的动作，跨局记录先由模型对照现场核实。</summary>
    private string FocusPrompt
    {
        get
        {
            if (input.ActiveTask is not { } task)
                return "确认正在推进的任务线符合 goal 后，用 focusUpdate(action=start) 记录。剧情能确认归属即可记录，步骤可暂缺。别为查看候选而打断剧情。";
            var resume = task.Run == input.History?.Index.Run ? "" : "上局记录先核实，确认后用 advance 续接。";
            return resume + "围绕 activeTask 推进，当前追踪和待办不能替换它。同线补记或换步用 advance，浏览、前置或偏离时省略 focusUpdate。偏离报 blocked，只指导恢复原任务，实际恢复才算成功。";
        }
    }

    /// <summary>开始时登记名称和完成标志。后续只能更新原任务进度或报告终止依据。</summary>
    private JsonNode FocusSchema()
    {
        if (input.ActiveTask is null)
            return JsonNode.Parse("""
                {"type":"object","description":"Commit to the task chain in progress. Uses taskUpdate.stepText or the confirmed trackedTask as checkpoint. Omit for candidates.",
                 "properties":{"action":{"type":"string","enum":["start"]},"name":{"type":"string"},
                   "finishWhen":{"type":"string","description":"这条具名任务线整体完成的可见标志。换步、结束对话或追踪消失均不算完成。"},
                   "evidence":{"type":"string","description":"Visible evidence of the active story or task, excluding plans and suggestions."}},
                 "required":["action","name","finishWhen","evidence"],"additionalProperties":false}
                """)!;
        return JsonNode.Parse("""
            {"type":"object","description":"恢复原任务或暂时偏离时省略。advance 配合 taskUpdate.stepText 更新同线进度。满足 finishWhen 才 complete。放弃整条任务需有原先认错任务、用户明确改意或任务不再可做的证据。",
             "properties":{"action":{"type":"string","enum":["advance","complete","abandon_wrong_identity","abandon_on_user_request","abandon_unavailable"]},
               "evidence":{"type":"string","description":"Visible proof for this change."}},
             "required":["action","evidence"],"additionalProperties":false}
            """)!;
    }

    /// <summary>可选的任务线记录无效时，只忽略这一项，保留同轮的观察结果与诊断请求。</summary>
    private TaskFocus? ReadFocusUpdate(JsonObject data, TaskUpdate? update)
    {
        if (!Continuous || data["focusUpdate"] is null) return null;
        try
        {
            var change = data["focusUpdate"]!.AsObject();
            return ParseFocus(change, update);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            Log("focus_ignored", new { reason = ex is ArgumentException ? "incomplete_change" : "invalid_format" });
            return null;
        }
    }

    /// <summary>状态只来自工具提交。拒绝无依据的释放和原地改名，保留已确认的名称和完成条件。</summary>
    private TaskFocus ParseFocus(JsonObject change, TaskUpdate? update)
    {
        var action = change["action"]?.GetValue<string>();
        // 恢复方案、按钮点击和未确认的候选不能成为任务线的进度。
        var checkpoint = (update?.Task ?? input.TrackedTask).Trim();
        var run = input.History?.Index.Run;
        if (change["evidence"]?.GetValue<string>().Trim() is not { Length: > 0 } evidence)
            throw new ArgumentException("Missing task evidence.");
        if (input.ActiveTask is not { } prior)
        {
            // 对话和过场可核实归属，却未必显示追踪。空步骤不使用计划或模型推测填充。
            if (action != "start" ||
                change["name"]?.GetValue<string>().Trim() is not { Length: > 0 } name ||
                change["finishWhen"]?.GetValue<string>().Trim() is not { Length: > 0 } finish)
                throw new ArgumentException("Missing task identity or completion condition.");
            return new(action, name, checkpoint, finish, evidence, run, _frame);
        }
        if (change.ContainsKey("name") || change.ContainsKey("finishWhen") ||
            action is not ("advance" or "complete" or "abandon_wrong_identity" or "abandon_on_user_request" or "abandon_unavailable") ||
            action == "advance" && (checkpoint.Length == 0 || update is null && checkpoint != prior.Checkpoint))
            throw new ArgumentException("Invalid task change.");
        return prior with
        {
            Action = action, Checkpoint = action == "advance" ? checkpoint : prior.Checkpoint,
            Evidence = evidence, Run = run, FrameId = _frame,
        };
    }
}
