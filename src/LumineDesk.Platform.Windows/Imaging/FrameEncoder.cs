using System.Diagnostics;
using System.Runtime.InteropServices;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Platform.Windows.Capture;

namespace LumineDesk.Platform.Windows.Imaging;

/// <summary>
/// 模型输入的预处理（原版 <c>process_frame</c>）与交接用的画面签名（原版 <c>continuity_observation</c>），
/// 缩放与颜色转换使用本地裁剪编译的 OpenCV。实机直接将缩放后的 BGR 编码为传输用 JPEG。
/// <para>
/// 原版先缩放 BGRA，再对小图转为 BGR；各通道独立计算，与整帧先转 BGR 的结果相同。
/// 原帧只包装为 Mat，不复制像素；中间图像复用，不为每帧分配。
/// </para>
/// </summary>
public sealed class FrameEncoder : IFrameEncoder, IDisposable
{
    /// <summary>签名的宽度。</summary>
    public const int SignatureWidth = 20;

    /// <summary>签名的高度。</summary>
    public const int SignatureHeight = 12;

    /// <summary>保护预处理用的中间图像。</summary>
    private readonly object _encodeLock = new();

    /// <summary>保护签名用的中间图像。</summary>
    private readonly object _signatureLock = new();

    /// <summary>预处理和 JPEG 编码的原生工作区。</summary>
    private readonly OpenCvWorkspace _encodeWorkspace;

    /// <summary>独立的签名工作区，允许动作线程与推理线程并行处理。</summary>
    private readonly OpenCvWorkspace _signatureWorkspace;

    /// <summary>指定输出质量时使用的会话级编码器，在编码锁内复用。</summary>
    private readonly TurboJpegEncoder? _jpeg;

    /// <summary>是否已释放工作区；分别在两把锁内检查。</summary>
    private bool _disposed;

    /// <summary>创建当前会话独享的 OpenCV 工作区。</summary>
    public FrameEncoder()
    {
        _encodeWorkspace = new OpenCvWorkspace();
        try
        {
            _signatureWorkspace = new OpenCvWorkspace();
        }
        catch
        {
            _encodeWorkspace.Dispose();
            throw;
        }
    }

    /// <summary>直接按传输质量编码，保留无参构造的原版行为。</summary>
    public FrameEncoder(int jpegQuality) : this()
    {
        // 质量 95 继续走原生 OpenCV 路径，保持原版逐字节输出。
        if (jpegQuality == CaptureSettings.DefaultJpegQuality)
        {
            return;
        }

        try
        {
            _jpeg = new TurboJpegEncoder(jpegQuality);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">帧不是本平台的截图帧。</exception>
    public EncodedFrame Encode(IFrameLease frame, FrameSize target)
    {
        var pixels = AsPixels(frame);
        lock (_encodeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var (width, height) = target.ComputeTarget(pixels.Width, pixels.Height);

            // 1. 缩小到目标尺寸（不放大），再转为 BGR。
            var started = Stopwatch.GetTimestamp();
            Preprocess(pixels, width, height, out var bgr, out var stride);
            var resizeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            // 2. 只编码一次。BGR 由 OpenCV 工作区持有，在锁释放前读取。
            started = Stopwatch.GetTimestamp();
            byte[] jpeg;
            if (_jpeg is null)
            {
                Check(OpenCvNative.Encode(_encodeWorkspace, out var data, out var length), _encodeWorkspace);
                jpeg = new byte[length];
                Marshal.Copy(data, jpeg, 0, length);
            }
            else
            {
                jpeg = _jpeg.Encode(bgr, width, checked((int)stride), height);
                GC.KeepAlive(_encodeWorkspace);
            }

            var encodeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return new EncodedFrame(jpeg, width, height, resizeMs, encodeMs);
        }
    }

    /// <summary>
    /// 画面签名：区域插值缩到 20×12，每个像素取 BGR 三通道均值的整数部分（原版 int(mean)），共 240 个值。
    /// </summary>
    public unsafe int[] ComputeSignature(IFrameLease frame)
    {
        var pixels = AsPixels(frame);
        lock (_signatureLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var signature = new int[SignatureWidth * SignatureHeight];
            fixed (int* output = signature)
            {
                Check(OpenCvNative.Signature(_signatureWorkspace, pixels.Data, pixels.Width, pixels.Height,
                    (nuint)pixels.Stride, output, signature.Length), _signatureWorkspace);
            }

            return signature;
        }
    }

    /// <summary>按网格中心采样 BGRA，每个颜色通道只取高三位，忽略透明度。只读本次租用帧。</summary>
    public unsafe int[] ComputeColorHistogram(IFrameLease frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var pixels = AsPixels(frame);
        const int columns = SignatureWidth * 4, rows = SignatureHeight * 4;
        var width = pixels.Width;
        var height = pixels.Height;
        if (width <= 0 || height <= 0 || pixels.Data == 0 || pixels.Stride < 4L * width) return [];
        var bins = new int[8 * 8 * 8];
        for (var row = 0; row < rows; row++)
        {
            var y = (2L * row + 1) * height / (2 * rows);
            var scan = (byte*)pixels.Data + y * pixels.Stride;
            for (var col = 0; col < columns; col++)
            {
                var x = (2L * col + 1) * width / (2 * columns);
                var pixel = scan + x * 4;
                bins[((pixel[2] >> 5) << 6) | ((pixel[1] >> 5) << 3) | (pixel[0] >> 5)]++;
            }
        }
        GC.KeepAlive(frame);
        return bins;
    }

    /// <summary>预处理后的 BGR 像素（测试用，与原版缩放结果逐字节比较），每行紧密排列。</summary>
    internal byte[] PreprocessedPixels(IFrameLease frame, FrameSize target)
    {
        var pixels = AsPixels(frame);
        lock (_encodeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var (width, height) = target.ComputeTarget(pixels.Width, pixels.Height);
            Preprocess(pixels, width, height, out var data, out var stride);
            var bytes = new byte[checked(width * height * 3)];
            for (var row = 0; row < height; row++)
            {
                Marshal.Copy(data + (nint)((nuint)row * stride), bytes, row * width * 3, width * 3);
            }

            return bytes;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // 固定锁顺序，等待正在执行的操作结束后再释放原生 Mat。
        lock (_encodeLock)
        lock (_signatureLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _jpeg?.Dispose();
            _encodeWorkspace.Dispose();
            _signatureWorkspace.Dispose();
        }
    }

    /// <summary>缩放（需要时）并转为 BGR；调用方持有 <see cref="_encodeLock"/>。</summary>
    private void Preprocess(IPixelFrame pixels, int width, int height, out nint data, out nuint stride) =>
        Check(OpenCvNative.Preprocess(_encodeWorkspace, pixels.Data, pixels.Width, pixels.Height,
            (nuint)pixels.Stride, width, height, out data, out stride), _encodeWorkspace);

    /// <summary>在工作区仍持锁时复制原生错误信息，将其转换为托管异常。</summary>
    private static void Check(int status, OpenCvWorkspace workspace)
    {
        if (status != 0)
        {
            throw new InvalidOperationException(Marshal.PtrToStringUTF8(OpenCvNative.Error(workspace)) ?? "OpenCV operation failed");
        }
    }

    /// <summary>取得像素访问接口。</summary>
    private static IPixelFrame AsPixels(IFrameLease frame) =>
        frame as IPixelFrame ?? throw new ArgumentException("Frame does not expose pixel data", nameof(frame));
}
