using System.Buffers.Binary;
using LumineDesk.Core.Ports;
using LumineDesk.Platform.Windows.Imaging;
using OpenCvSharp;

namespace LumineDesk.Platform.Windows.Tests.Imaging;

/// <summary>用独立编解码器构造大幅 PNG，核对转换后的格式、尺寸、色序与回退。</summary>
public sealed class GuideImageEncoderTests
{
    /// <summary>包含彩色噪声、纯色标记和可选透明像素。图像仅在内存中用于测试。</summary>
    private static GuideImage Sample(bool transparent = false)
    {
        var pixels = new byte[800 * 600 * 4];
        new Random(123).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        using var mat = Mat.FromPixelData(600, 800, MatType.CV_8UC4, pixels);
        Cv2.Rectangle(mat, new Rect(90, 60, 130, 90), new Scalar(13, 49, 223, 255), -1);
        if (transparent) pixels[^1] = 0;
        Cv2.ImEncode(".png", mat, out var png);
        return new("image/png", png);
    }

    /// <summary>默认转换不裁剪不缩小，游戏 UI 里的彩色标记应保持原来位置与色序。</summary>
    [Fact]
    public async Task ConvertsLargeOpaqueImageWithoutMovingMarkers()
    {
        var source = Sample();
        var encoder = new GuideImageEncoder();
        var output = await encoder.EncodeAsync(source, default);
        Assert.Equal("image/jpeg", output.MediaType);
        Assert.True(output.Content.Length < source.Content.Length);
        using var decoded = Cv2.ImDecode(output.Content, ImreadModes.Color);
        Assert.Equal((800, 600), (decoded.Width, decoded.Height));
        var color = decoded.At<Vec3b>(95, 174);
        Assert.InRange((int)color.Item0, 9, 17);
        Assert.InRange((int)color.Item1, 45, 53);
        Assert.InRange((int)color.Item2, 219, 227);
        Assert.Same(output, await encoder.EncodeAsync(output, default));
    }

    /// <summary>透明、动画、损坏、超预算和小图均保留原字节，取消需直接向上传递。</summary>
    [Fact]
    public async Task PreservesNonCandidatesAndPropagatesCancellation()
    {
        var encoder = new GuideImageEncoder();
        var alpha = Sample(true);
        var plain = Sample();
        var large = plain with { Content = plain.Content.ToArray() };
        BinaryPrimitives.WriteUInt32BigEndian(large.Content.AsSpan(16), 50000);
        var animated = plain with { Content = plain.Content.ToArray() };
        "acTL"u8.CopyTo(animated.Content.AsSpan(37));
        var corrupt = plain with { Content = plain.Content[..300000] };
        var small = plain with { Content = plain.Content[..2000] };
        foreach (var image in new[] { alpha, large, animated, corrupt, small })
            Assert.Same(image, await encoder.EncodeAsync(image, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => encoder.EncodeAsync(plain, new(true)));
    }
}
