using LumineDesk.Core.Configuration;

namespace LumineDesk.Core.Ports;

/// <summary>
/// 图像处理（Platform 实现，原版 <c>process_frame</c> 与 continuity 的画面签名）。
/// </summary>
public interface IFrameEncoder
{
    /// <summary>
    /// 按 <see cref="FrameSize.ComputeTarget"/> 线性插值缩小（不放大），再以质量 95 编码为 JPEG。
    /// </summary>
    EncodedFrame Encode(IFrameLease frame, FrameSize target);

    /// <summary>
    /// 计算画面签名：INTER_AREA 缩到 20x12，每个像素取三通道均值后截断为整数，按行展开为 240 个值。
    /// </summary>
    int[] ComputeSignature(IFrameLease frame);

    /// <summary>可选的助手交接核对数据。同一采样规模下按颜色区间计数，不支持时返回空数组。</summary>
    int[] ComputeColorHistogram(IFrameLease frame) => [];
}
