namespace LumineDesk.Core.Ports;

/// <summary>仅为助手正在读取的公开配图减少上传量。保留分辨率，无法优化时返回原图。</summary>
public interface IGuideImageEncoder
{
    /// <summary>在助手的调用链上处理单张图片。整轮或本次阅读取消时停止处理。</summary>
    Task<GuideImage> EncodeAsync(GuideImage image, CancellationToken token);
}
