using System.Text.Json.Nodes;
using LumineDesk.Core.Ports;
using LumineDesk.Core.Protocol;

namespace LumineDesk.Core.Agent;

/// <summary>受阻时逐步交接。调度只负责权限、帧和执行回执，操作及其成效由同一个助手决定。</summary>
internal sealed partial class SupervisorWorker
{
    /// <summary>本步按稳定标识归档的对象状态，不跨游戏或步骤复用。</summary>
    private SceneObject[] _board = [];

    /// <summary>只有串行观察线程在有效回包后追加。动作线程不读取、不复制历史记录。</summary>
    private System.Collections.Immutable.ImmutableList<SceneChange> _boardHistory = [];

    /// <summary>按实际追踪步骤和任务线隔离。改写检查方法、前置说明不改变物体身份。</summary>
    private void CommitBoard(AdvisorInput input, Assessment result, string trackedTask)
    {
        var focus = result.FocusUpdate;
        if (result.State == "complete" || focus is { Action: not ("start" or "advance") } ||
            focus is not null && input.ActiveTask is { } previous && previous.Name != focus.Name ||
            input.TrackedTask.Length > 0 && trackedTask != input.TrackedTask)
        {
            _board = [];
            _boardHistory = [];
            return;
        }
        if (result.Board is { } board) _board = board;
        if (result.BoardEdits is { Length: > 0 } edits) _boardHistory = _boardHistory.AddRange(edits);
    }

    /// <summary>只保存单次诊断的调用权限和指针。持续接管属于工作者。</summary>
    private sealed class StepLease
    {
        /// <summary>拒绝已结束诊断滞留的委托。</summary>
        internal volatile bool Closed;

        /// <summary>只能由紧接上一次成功定位的步骤使用一次。</summary>
        internal GameStep? Point;
    }

    /// <summary>可逐切片执行且末尾松键的一批动作。</summary>
    internal sealed record StepBatch(string Id, ActionSlice[] Actions, GameStep? Pointer = null);

    /// <summary>只有下一次有效采样能消费。完成由执行记录通知，不以领取代替执行。</summary>
    private sealed class StepRequest(StepBatch batch, Sample source, CancellationToken token)
    {
        /// <summary>已在本地验证的动作。</summary>
        internal readonly StepBatch Batch = batch;
        /// <summary>模型决策时的帧。</summary>
        internal readonly Sample Source = source;
        /// <summary>本轮及会话取消令牌。</summary>
        internal readonly CancellationToken Token = token;
        /// <summary>交接给执行器的观察编号，-1 表示未领取。</summary>
        internal int Index = -1;
        /// <summary>返回实际动作帧，空值表示交接失效。</summary>
        internal readonly TaskCompletionSource<int?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>同一时刻最多一个请求，执行后必须重新取图。</summary>
    private volatile StepRequest? _step;

    /// <summary>无操作时不计算任何额外签名。</summary>
    internal bool NeedsStep => _step is { Index: -1 };

    /// <summary>等待超时、撤销或取消后拒绝尚未执行的请求。</summary>
    internal bool StepActive(string id) => _step is { } command && command.Batch.Id == id &&
        !command.Token.IsCancellationRequested && !_stop.IsCancellationRequested &&
        _inspection is { } window && window.End > _context.Clock.Now && !command.Done.Task.IsCompleted;

    /// <summary>信任边界只接受有限的游戏动作，移动按 30 Hz 分解，转向在短时间内均匀分配。</summary>
    internal static ActionSlice[] Slices(GameStep step)
    {
        if (step.Actions is not null || step.Op == "burst") return BurstSlices(step);
        var (op, amount, dx, dy) = step;
        var count = step switch
        {
            ("w" or "a" or "s" or "d", > 0 and <= 3500, 0, 0) => Math.Max(1, (amount + 16) * 30 / 1000),
            ("f" or "m" or "j" or "esc" or "space" or "t" or "x" or "v" or "tab", 0, 0, 0) => 2,
            ("jump_forward", 0, 0, 0) => 30,
            ("double_space", 0, 0, 0) => 10,
            ("point", 0, >= 1 and <= 999, >= 1 and <= 999) => 1,
            ("scroll", >= -3 and <= 3 and not 0, 0, 0) => 1,
            ("look", 0, >= -900 and <= 900, >= -450 and <= 450) when dx != 0 || dy != 0 => 6,
            _ => throw new ArgumentException("Invalid game step.")
        };
        if (op == "point") return [ActionSlice.Empty];
        string[] keys = op switch { "scroll" or "look" => [], "jump_forward" => ["w"], "double_space" => ["space"], _ => [op] };
        var actions = new ActionSlice[count + 1];
        for (var i = 0; i < count; i++)
        {
            var held = op switch
            {
                "jump_forward" when i is 4 or 5 => new[] { "w", "space" },
                "double_space" when i is >= 2 and < 8 => [],
                _ => keys,
            };
            actions[i] = new(dx * (i + 1) / count - dx * i / count, dy * (i + 1) / count - dy * i / count,
                op == "scroll" ? amount : 0, held);
        }
        actions[^1] = ActionSlice.Empty;
        return actions;
    }

    /// <summary>先验证整组，再一次性排队。复用单步的按下和松开时序，间隔只产生空切片。</summary>
    private static ActionSlice[] BurstSlices(GameStep step)
    {
        const int budget = 105; // 一次最长移动，3500 ms，最后松键另计。
        if (step is not ("burst", 0, 0, 0) || step.Actions is not { Length: > 0 and <= budget } parts)
            throw new ArgumentException("Expected a flat burst of short game actions.");
        var batch = new List<ActionSlice>(budget + 1);
        foreach (var part in parts)
        {
            if (part is null || part.Actions is not null)
                throw new ArgumentException("Nested actions are not allowed.");
            if (part is ("delay", > 0 and <= 3500, 0, 0))
            {
                if (batch.Count == 0) throw new ArgumentException("Delay must be between actions.");
                batch.AddRange(Enumerable.Repeat(ActionSlice.Empty, Math.Max(1, (part.Amount + 16) * 30 / 1000)));
            }
            else
            {
                if (part.Op is not ("w" or "a" or "s" or "d" or "look" or "space" or "double_space"
                    or "jump_forward" or "t" or "v" or "x"))
                    throw new ArgumentException("This action requires a separate step.");
                batch.AddRange(Slices(part));
            }
            if (batch.Count > budget + 1)
                throw new ArgumentException("Burst exceeds one 3500 ms movement window.");
        }
        if (parts[^1].Op == "delay") throw new ArgumentException("End with an action.");
        return batch.ToArray();
    }

    /// <summary>按指定鼠标键拖动，复用 1080p 位移基准和已核实的起点。按住后平滑移动，最后松开。</summary>
    internal static ActionSlice[] Drag(GameStep start, GameStep end)
    {
        if (start is not ("point", 0, >= 1 and <= 999, >= 1 and <= 999) ||
            end is not ("drag" or "right_drag", 0, >= 1 and <= 999, >= 1 and <= 999))
            throw new ArgumentException("Point and drag must stay inside the image.");
        var dx = (end.Dx - start.Dx) * 1920 / 1000;
        var dy = (end.Dy - start.Dy) * 1080 / 1000;
        if (Math.Abs(dx) + Math.Abs(dy) < 16) throw new ArgumentException("Drag distance too short.");
        const int count = 12;
        var actions = new ActionSlice[count + 3];
        var button = end.Op == "right_drag" ? KeyNames.RightMouse : KeyNames.LeftMouse;
        actions[0] = new(0, 0, 0, [button]);
        for (var i = 1; i <= count; i++)
            actions[i] = new(dx * i / count - dx * (i - 1) / count, dy * i / count - dy * (i - 1) / count, 0, [button]);
        actions[^2] = actions[0];
        actions[^1] = ActionSlice.Empty;
        return actions;
    }

    /// <summary>校验与取景时的签名，原子登记领取帧。交接失效则只返回新画面。</summary>
    internal StepBatch? TakeStep(int[] signature, int[] colors, int observation)
    {
        var item = _step;
        if (item is null || observation < 0 || Interlocked.CompareExchange(ref item.Index, observation, -1) != -1)
            return null;
        if (StepActive(item.Batch.Id) && _transitionFrame is null && signature.Length > 0 &&
            signature.Length == item.Source.Signature.Length &&
            !SceneChanged(item.Source.Signature, item.Source.Colors, new([], signature, 0, 0, 0, colors)))
            return item.Batch;
        item.Done.TrySetResult(null);
        return null;
    }

    /// <summary>只承认这次动作的已执行记录，忽略同一时间的空操作和旧请求。</summary>
    private void CompleteStep(JsonObject record)
    {
        var item = _step;
        if (item is null || record.GetString("advisor_step_id") != item.Batch.Id ||
            record.GetInt("observation_index") != item.Index) return;
        item.Done.TrySetResult(record.GetString("action_status") == "executed" &&
            !record.GetBool("advisor_step_cancelled") && record.GetDouble("action_completed_at_unix") is not null
            ? item.Index + 1 : null);
    }

    /// <summary>在决策间维持限时静止。取景时排空在途输入，动作后等游戏刷新；超时和故障时不重放。</summary>
    private async Task<StepReceipt> PerformStepAsync(GameStep step, StepLease lease, Sample frame,
        Func<CancellationToken, Task<AdvisorView>> refresh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var burst = step.Op == "burst";
        if (!burst && step.Actions is not null) throw new ArgumentException("Unexpected action list.");
        var now = _context.Clock.Now;
        if (lease.Closed) throw new InvalidOperationException("This review has ended.");
        var active = _inspection;
        var owner = active?.Control;
        var ready = owner is not null && active!.End > now;
        var observe = step is { Op: "begin", Amount: 0, Dx: 0, Dy: 0 };
        var click = step is { Op: "click", Amount: 0, Dx: 0, Dy: 0 };
        var direct = step is { Op: "click_at", Amount: 0, Dx: >= 1 and <= 999, Dy: >= 1 and <= 999 };
        var drag = step.Op is "drag" or "right_drag";
        var consume = click || drag;
        var pointer = consume ? lease.Point : step.Op == "point" || direct ? step : null;
        lease.Point = null;
        if (owner is not null && !ready && !observe)
            return new(await refresh(token), null, "Input remains paused. Use begin again for a fresh view.", owner with { Expired = true });
        if (consume && (pointer is null || !ready))
            return new(await refresh(token), null, "No verified position. Use point first.", owner);
        ActionSlice[]? actions = observe ? null : drag ? Drag(pointer!, step) : click || direct
            ? [new(0, 0, 0, ["LMB"]), ActionSlice.Empty] : Slices(step);
        // 独立短动作临时占用。逐步接管持续到明确交还，短动作、取图和网络中断均不隐式交还。
        var standalone = burst && owner is null;
        if (!standalone) owner ??= new(frame.Id, now);
        _inspection = new(now, Math.Max(now + InspectionSeconds, ready ? active!.End : now),
            ForStep: true, Control: owner);
        if (observe || !ready && !burst)
        {
            if (!ready) await Task.Delay(650, token);
            var view = await refresh(token);
            if (active?.Control is null) owner = owner! with { StartFrame = view.FrameId };
            if (observe && step.Intent is { ReleaseWhen.Length: > 0 } intent &&
                (owner!.ReleaseWhen is null || intent.ReviseRelease))
                owner = owner with { ReleaseWhen = intent.ReleaseWhen };
            _inspection = _inspection with { Control = owner };
            return new(view, null, observe ? null : "Prepared a new view only. Check it before acting.", owner);
        }
        try
        {
            if (standalone) await Task.Delay(650, token);
            return await ExecuteStepAsync(step, lease, frame, refresh, token, actions!,
                consume ? pointer! with { Op = step.Op } : pointer);
        }
        finally
        {
            if (standalone) _inspection = null;
        }
    }

    /// <summary>逐步操作和整组操作共用一次领取、真实执行回执与事后取图。</summary>
    private async Task<StepReceipt> ExecuteStepAsync(GameStep step, StepLease lease, Sample frame,
        Func<CancellationToken, Task<AdvisorView>> refresh, CancellationToken token,
        ActionSlice[] actions, GameStep? pointer)
    {
        token.ThrowIfCancellationRequested();
        var command = new StepRequest(new(Guid.NewGuid().ToString("N"), actions, pointer), frame, token);
        // 在发出操作前记录未确认状态。即使回执或后续取图中断，重试也只读取现场。
        var intent = step.Intent;
        var input = new SceneInput(frame.Id, step with { Intent = null }, intent?.Expected ?? "", null, "Unconfirmed");
        if (_inspection is { Control: { } owner } current)
            _inspection = current with { Control = owner with { LastInput = input,
                Before = new(frame.Id, frame.At, frame.Jpeg), After = null, ResultFrame = null } };
        _step = command;
        int? executed;
        try { executed = await command.Done.Task.WaitAsync(TimeSpan.FromSeconds(6), token); }
        catch (TimeoutException) { executed = null; }
        finally { _step = null; }
        var rejected = executed is null ? "Scene changed, pointer unavailable or execution unconfirmed. Check this frame." : null;
        if (_inspection is { Control: { } prior } held)
        {
            var change = executed.HasValue && intent is { ReleaseWhen.Length: > 0 } &&
                (prior.ReleaseWhen is null || intent.ReviseRelease);
            _inspection = held with { Control = prior with {
                ExecutedBatches = prior.ExecutedBatches + (executed.HasValue ? 1 : 0),
                ReleaseWhen = change ? intent!.ReleaseWhen : prior.ReleaseWhen,
                LastInput = input with { Executed = executed, Rejected = rejected } } };
        }
        if (executed.HasValue && step.Op == "point") lease.Point = step;
        if (step.Op != "burst")
            await Task.Delay(step.Op is "f" or "m" or "j" or "esc" or "click" or "click_at" or "drag" or "right_drag" or "tab" ? 700 : 300, token);
        var after = await refresh(token);
        if (_inspection is { Control: { } completed } window)
            _inspection = window with { Control = completed with {
                After = new(after.FrameId, after.At, after.Jpeg), ResultFrame = after.FrameId } };
        return new(after, executed, rejected, _inspection?.Control);
    }
}
