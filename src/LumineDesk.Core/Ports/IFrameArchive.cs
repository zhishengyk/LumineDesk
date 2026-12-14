namespace LumineDesk.Core.Ports;

/// <summary>可选的原图回看。运行和帧号由助手历史限定，存储位置和请求编号不交给模型。</summary>
public interface IFrameArchive
{
    /// <summary>在后台日志线程登记推理帧。没有请求编号的等待帧不登记。</summary>
    void Index(Guid run, int frameId, Guid requestId);

    /// <summary>只读取指定运行中明确登记且校验通过的图片，未命中由调用者列出。</summary>
    Task<IReadOnlyDictionary<int, byte[]>> ReadAsync(Guid run, int[] frameIds, CancellationToken token);
}
