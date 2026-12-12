namespace LumineDesk.Core.Configuration;

/// <summary>
/// 截图设置。
/// </summary>
public sealed class CaptureSettings
{
    /// <summary>保持原版 OpenCV JPEG 编码质量。</summary>
    public const int DefaultJpegQuality = 95;

    /// <summary>截图方式，默认 WGC。</summary>
    public CaptureMode Mode { get; set; } = CaptureMode.Wgc;

    /// <summary>模型输入最大分辨率 "WxH" 或 "auto"，默认 1280x720。</summary>
    public string FrameSize { get; set; } = Configuration.FrameSize.DefaultSpec;

    /// <summary>从预处理像素直接编码 JPEG 的质量。旧配置缺省时沿用原版。</summary>
    public int JpegQuality
    {
        get;
        set => field = Math.Clamp(value, 1, 100);
    } = DefaultJpegQuality;
}
