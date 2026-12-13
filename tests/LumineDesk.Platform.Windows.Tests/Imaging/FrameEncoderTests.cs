using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Platform.Windows.Capture;
using LumineDesk.Platform.Windows.Imaging;
using OpenCvSharp;

namespace LumineDesk.Platform.Windows.Tests.Imaging;

/// <summary>
/// 本地裁剪版 OpenCV 帧编码器与 <see cref="OpenCvFrameEncoder"/> 以及 Python cv2 的金标结果比较。
/// </summary>
public sealed class FrameEncoderTests : IDisposable
{
    /// <summary>cv2 生成的期望结果。</summary>
    private static readonly JsonObject Golden =
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "imaging_golden.json")))!.AsObject();

    /// <summary>缓冲池。</summary>
    private readonly FrameBufferPool _pool = new();

    /// <summary>对照用的 OpenCV 实现。</summary>
    private readonly OpenCvFrameEncoder _opencv = new();

    /// <summary>与独立 OpenCV 从原始 BGR 一次编码的结果逐字节对比，防止先编码再转码。</summary>
    [Theory]
    [InlineData(1280, 720, 72)]
    [InlineData(1920, 1080, 72)]
    [InlineData(1280, 720, 95)]
    [InlineData(1280, 720, 1)]
    [InlineData(1280, 720, 100)]
    public void EncodesDirectlyAtRequestedQuality(int width, int height, int quality)
    {
        using var frame = TestFrames.Pattern(_pool, width, height);
        var size = FrameSize.Parse("1280x720");
        using var encoder = new FrameEncoder(quality);
        var result = encoder.Encode(frame, size);
        Assert.Equal((1280, 720), (result.Width, result.Height));

        var pixels = _opencv.PreprocessedPixels(frame, size);
        using var bgr = Mat.FromPixelData(720, 1280, MatType.CV_8UC3, pixels);
        Cv2.ImEncode(".jpg", bgr, out var expected, new ImageEncodingParam(ImwriteFlags.JpegQuality, quality));
        Assert.NotEmpty(expected);

        // 复用压缩缓冲后，前一帧仍然可供网络线程使用。
        using var next = TestFrames.Solid(_pool, 640, 360, 77);
        encoder.Encode(next, size);
        Assert.Equal(expected, result.Jpeg);
    }

    /// <summary>防止无效质量传给原生库。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void RejectsInvalidQuality(int quality) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameEncoder(quality));

    /// <summary>游戏窗口尺寸 × 模型输入尺寸：恰好一半、非整数比例、窗口化（客户区不规则）、不缩放、源图比目标小。</summary>
    public static IEnumerable<object[]> Cases() =>
        from window in new[] { (1920, 1080), (2560, 1440), (1366, 768), (1920, 1009), (1280, 720), (800, 600), (641, 359), (17, 19), (1, 1) }
        from frameSize in new[] { "1280x720", "960x540", "864x480", "auto" }
        select new object[] { window.Item1, window.Item2, frameSize };

    /// <summary>JPEG 字节、尺寸和签名都与 OpenCV 实现相同。</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesOpenCvFrameEncoder(int width, int height, string frameSize)
    {
        using var frame = TestFrames.Pattern(_pool, width, height);
        var size = FrameSize.Parse(frameSize);
        using var encoder = new FrameEncoder();
        var expected = _opencv.Encode(frame, size);
        var actual = encoder.Encode(frame, size);
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        Assert.Equal(expected.Jpeg, actual.Jpeg);
        Assert.Equal(_opencv.PreprocessedPixels(frame, size), encoder.PreprocessedPixels(frame, size));
        Assert.Equal(_opencv.ComputeSignature(frame), encoder.ComputeSignature(frame));
    }

    /// <summary>缩放后的像素和 JPEG 与 Python cv2 按原版流程（整帧 BGRA→BGR 后缩放、编码）的结果相同。</summary>
    [Theory]
    [MemberData(nameof(OpenCvFrameEncoderTests.Cases), MemberType = typeof(OpenCvFrameEncoderTests))]
    public void MatchesPythonCv2Golden(string frameSize)
    {
        var expected = Golden["cases"]!.AsArray().Single(item => item!["frame_size"]!.GetValue<string>() == frameSize)!;
        using var frame = TestFrames.Pattern(_pool);
        using var encoder = new FrameEncoder();

        var bgr = encoder.PreprocessedPixels(frame, FrameSize.Parse(frameSize));

        Assert.Equal(expected["pixels_sha256"]!.GetValue<string>(), Convert.ToHexStringLower(SHA256.HashData(bgr)));

        var encoded = encoder.Encode(frame, FrameSize.Parse(frameSize));
        Assert.Equal(expected["width"]!.GetValue<int>(), encoded.Width);
        Assert.Equal(expected["height"]!.GetValue<int>(), encoded.Height);
        Assert.Equal(expected["jpeg_sha256"]!.GetValue<string>(), Convert.ToHexStringLower(SHA256.HashData(encoded.Jpeg)));
        Assert.True(encoded.ResizeMs >= 0 && encoded.EncodeMs > 0);
    }

    /// <summary>签名与原版 int(mean(INTER_AREA 20×12)) 完全相同；纯色画面的签名为该颜色。</summary>
    [Fact]
    public void Signature_MatchesGoldenAndSolid()
    {
        using var encoder = new FrameEncoder();
        using (var frame = TestFrames.Pattern(_pool))
        {
            var expected = Golden["signature"]!.AsArray().Select(value => value!.GetValue<int>()).ToArray();
            Assert.Equal(expected, encoder.ComputeSignature(frame));
        }

        using var solid = TestFrames.Solid(_pool, 640, 360, 77);
        Assert.All(encoder.ComputeSignature(solid), value => Assert.Equal(77, value));
    }

    /// <summary>颜色直方图固定取样规模，支持小图、奇数尺寸、行填充和不同透明度。</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(123, 79)]
    [InlineData(1280, 720)]
    public void ColorHistogramSamplesBgra(int width, int height)
    {
        using var encoder = new FrameEncoder();
        var buffer = _pool.Rent(width, height);
        using var frame = new CapturedFrame(buffer, 1, 0, 0);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = buffer.Pixels.Slice(y * buffer.Stride + x * 4, 4);
                pixel[0] = 63;
                pixel[1] = 128;
                pixel[2] = 255;
                pixel[3] = (byte)(x & 255);
            }
        }
        var colors = encoder.ComputeColorHistogram(frame);
        Assert.Equal(512, colors.Length);
        Assert.Equal(80 * 48, colors.Sum());
        Assert.Equal(80 * 48, colors[7 * 64 + 4 * 8 + 1]);
    }

    /// <summary>动作线程计算签名时，推理线程仍能编码，两个复用工作区互不覆盖。</summary>
    [Fact]
    public async Task EncodeAndSignature_CanRunConcurrently()
    {
        using var frame = TestFrames.Pattern(_pool);
        using var encoder = new FrameEncoder();
        var size = FrameSize.Parse("960x540");
        var expectedJpeg = _opencv.Encode(frame, size).Jpeg;
        var expectedSignature = _opencv.ComputeSignature(frame);
        await Task.WhenAll(
            Task.Run(() =>
            {
                for (var i = 0; i < 12; i++)
                {
                    Assert.Equal(expectedJpeg, encoder.Encode(frame, size).Jpeg);
                }
            }),
            Task.Run(() =>
            {
                for (var i = 0; i < 12; i++)
                {
                    Assert.Equal(expectedSignature, encoder.ComputeSignature(frame));
                }
            }));
    }

    /// <summary>释放原生工作区后禁止继续访问，重复释放安全。</summary>
    [Fact]
    public void Dispose_IsIdempotentAndRejectsFurtherWork()
    {
        using var frame = TestFrames.Pattern(_pool, 64, 48);
        var encoder = new FrameEncoder();
        encoder.Dispose();
        encoder.Dispose();
        Assert.Throws<ObjectDisposedException>(() => encoder.Encode(frame, FrameSize.Auto));
        Assert.Throws<ObjectDisposedException>(() => encoder.ComputeSignature(frame));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _opencv.Dispose();
        _pool.Dispose();
    }
}
