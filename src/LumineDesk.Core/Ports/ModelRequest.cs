namespace LumineDesk.Core.Ports;

/// <summary>
/// 一次推理请求：system prompt 与当前帧。服务端自己维护历史，请求中只带当前一轮。
/// </summary>
/// <param name="SystemPrompt">完整的 system prompt。</param>
/// <param name="Jpeg">当前帧的 JPEG 字节；为 null 时不带图片。</param>
/// <param name="ObservationIndex">观察序号，reasoning 模式下写入最后一条消息，便于把历史与本地帧对应。</param>
/// <param name="Hint">经过时效与画面检查的可选文本。</param>
public sealed record ModelRequest(string SystemPrompt, byte[]? Jpeg, int ObservationIndex, AdvisorHint? Hint = null);
