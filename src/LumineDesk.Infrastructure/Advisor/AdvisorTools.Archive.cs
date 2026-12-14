using System.Text.Json;
using System.Text.Json.Nodes;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>回看本局或同一目标历史观察引用的已归档推理图，不把路径和主机名作为参数。</summary>
internal sealed partial class AdvisorTools
{
    /// <summary>编号对应观察中的 frameId，绝不把归档内部序号当成帧号。</summary>
    private static readonly JsonNode ArchiveSchema = JsonNode.Parse("""
        {"type":"function","function":{"name":"archive_frames",
        "description":"Compare original gameplay JPEGs by exact frame ids, even after cache eviction. For another run, first look up run and frameId in read_history observations for this goal. Waiting steps and missing frames may have no image. Use the actual frameId, not the observation record id.",
        "parameters":{"type":"object","properties":{
          "run":{"type":"string","description":"Run from a prior observation. Defaults to the current run."},
          "ids":{"type":"array","items":{"type":"integer","minimum":1},"minItems":1,"uniqueItems":true}
        },"required":["ids"],"additionalProperties":false}}}
        """)!;

    /// <summary>按请求顺序附图。访问失败只影响本次回看，不阻断推理、动作或其他工具。</summary>
    private async Task<string> ReadArchiveAsync(JsonObject args, List<object> images, CancellationToken token)
    {
        var index = _history!.Snapshot.Index;
        var requested = args["run"]?.GetValue<string>() ?? index.Run;
        if (!Guid.TryParseExact(requested, "N", out var run) || input.GuideRuns?.Contains(run) != true)
            return "Unknown run for this goal.";
        var ids = args["ids"]?.Deserialize<int[]>()?.Distinct().ToArray();
        if (ids is not { Length: > 0 } || ids.Any(i => i <= 0 ||
                (requested.Equals(index.Run, StringComparison.OrdinalIgnoreCase) && i > _frame)))
            return "Choose positive frame ids already observed in this run.";
        IReadOnlyDictionary<int, object> found;
        try
        {
            if (archive is SshFrameArchive ssh && ssh.RelayFor(settings) is { } relay)
                found = await relay.LocateAsync(ssh.Resolve(run, ids, token), token).ConfigureAwait(false);
            else
                found = (await archive!.ReadAsync(run, ids, token).ConfigureAwait(false))
                    .ToDictionary(p => p.Key, p => HistoryTools.Image(p.Value));
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Log("archive_unavailable", new { error = error.GetType().Name });
            return "Archive temporarily unavailable. No images attached.";
        }
        token.ThrowIfCancellationRequested();
        foreach (var id in ids)
        {
            if (!found.TryGetValue(id, out var image)) continue;
            images.Add(new { type = "text", text = $"Archived game image, run {run:N}, frameId {id} (not live)" });
            images.Add(image);
        }
        _priorReads++;
        var response = new { run = run.ToString("N"), attached = ids.Where(found.ContainsKey).ToArray(),
            missing = ids.Where(i => !found.ContainsKey(i)).ToArray() };
        Log("archive_frames", response);
        return JsonSerializer.Serialize(response, Json);
    }
}
