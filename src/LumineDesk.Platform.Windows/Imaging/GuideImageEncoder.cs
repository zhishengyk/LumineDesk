using System.Buffers.Binary;
using System.Runtime.InteropServices;
using LumineDesk.Core.Ports;
using Microsoft.Extensions.Logging;
using Windows.Graphics.Imaging;

namespace LumineDesk.Platform.Windows.Imaging;

/// <summary>用系统 PNG 解码器和本次独立的 TurboJPEG 句柄转换大幅公开配图，不占用游戏帧编码器。</summary>
public sealed class GuideImageEncoder(ILogger<GuideImageEncoder>? logger = null) : IGuideImageEncoder
{
    /// <summary>控制解码时的工作集。超出预算的长图仍可按原格式读取。</summary>
    private const int MaxPixels = 16 * 1024 * 1024;

    /// <summary>小图原样发送。大图先校验格式、尺寸和动画标志，再请求一次完整解码。</summary>
    public async Task<GuideImage> EncodeAsync(GuideImage image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (image.MediaType != "image/png" || !CanConvert(image.Content)) return image;
        try
        {
            using var content = new MemoryStream(image.Content, writable: false);
            using var stream = content.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream)
                .AsTask(token).ConfigureAwait(false);
            if (decoder.FrameCount != 1 || (ulong)decoder.PixelWidth * decoder.PixelHeight > MaxPixels) return image;
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb)
                .AsTask(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var jpeg = Compress(data.DetachPixelData(), (int)decoder.PixelWidth, (int)decoder.PixelHeight);
            token.ThrowIfCancellationRequested();
            return jpeg is { Length: > 0 } && jpeg.Length < image.Content.Length ? new("image/jpeg", jpeg) : image;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
            IOException or NotSupportedException or ExternalException or DllNotFoundException or
            EntryPointNotFoundException or FormatException)
        {
            token.ThrowIfCancellationRequested();
            logger?.LogWarning("Guide conversion kept PNG ({Type}, {Code})", ex.GetType().Name, ex.HResult);
            return image;
        }
    }

    /// <summary>只处理普通的八位静态图。含方向信息的原图不转换，以免丢失作者的旋转设置。</summary>
    private static bool CanConvert(ReadOnlySpan<byte> png)
    {
        if (png.Length < 256 * 1024 || png is not [137, 80, 78, 71, 13, 10, 26, 10, ..] ||
            !png[12..16].SequenceEqual("IHDR"u8) || png[24] != 8 ||
            png.IndexOf("acTL"u8) >= 0 || png.IndexOf("eXIf"u8) >= 0) return false;
        var width = BinaryPrimitives.ReadUInt32BigEndian(png[16..]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(png[20..]);
        return width is > 0 and <= 65535 && height is > 0 and <= 65535 && (ulong)width * height <= MaxPixels;
    }

    /// <summary>就地把不透明 BGRA 重排成 BGR，不再分配整帧。遇到透明像素则保留原始 PNG。</summary>
    private static unsafe byte[]? Compress(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height * 4 != bgra.Length) return null;
        for (int i = 0, j = 0; i < bgra.Length; i += 4)
        {
            if (bgra[i + 3] != 255) return null;
            bgra[j++] = bgra[i];
            bgra[j++] = bgra[i + 1];
            bgra[j++] = bgra[i + 2];
        }
        using var encoder = new TurboJpegEncoder(90);
        fixed (byte* start = bgra) return encoder.Encode((nint)start, width, width * 3, height);
    }
}
