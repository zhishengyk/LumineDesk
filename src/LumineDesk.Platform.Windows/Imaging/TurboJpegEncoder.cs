using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LumineDesk.Platform.Windows.Imaging;

/// <summary>直接读取 OpenCV 的 BGR 数据。句柄及输出缓冲仅由所属帧编码器在锁内复用。</summary>
internal sealed partial class TurboJpegEncoder : SafeHandleZeroOrMinusOneIsInvalid
{
    /// <summary>TurboJPEG 兼容接口的 BGR 像素格式。</summary>
    private const int Bgr = 1;

    /// <summary>与 OpenCV 默认值一致的 4:2:0 色度采样。</summary>
    private const int Subsample420 = 2;

    /// <summary>禁止原生库重新分配托管缓冲区。</summary>
    private const int NoRealloc = 1024;

    /// <summary>使用与 OpenCV 一致的精确整数 DCT，避免较低质量下切换到快速近似算法。</summary>
    private const int AccurateDct = 4096;

    /// <summary>JPEG 质量。</summary>
    private readonly int _quality;

    /// <summary>按最大编码长度分配，压缩期间固定地址。</summary>
    private byte[] _buffer = [];

    /// <summary>创建本次运行专用的压缩句柄。</summary>
    internal TurboJpegEncoder(int quality) : base(true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(quality, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quality, 100);
        _quality = quality;
        SetHandle(Init());
        if (IsInvalid)
        {
            throw new InvalidOperationException("TurboJPEG initialization failed");
        }
    }

    /// <summary>只复制有效字节，返回的 JPEG 不受后续帧复用缓冲影响。</summary>
    internal unsafe byte[] Encode(nint bgr, int width, int stride, int height)
    {
        var required = checked((int)BufferSize(width, height, Subsample420));
        if (_buffer.Length < required)
        {
            _buffer = GC.AllocateUninitializedArray<byte>(required);
        }

        fixed (byte* start = _buffer)
        {
            var output = (nint)start;
            uint length = (uint)_buffer.Length;
            if (Compress(this, bgr, width, stride, height, Bgr, ref output, ref length,
                    Subsample420, _quality, NoRealloc | AccurateDct) != 0 || output != (nint)start ||
                length == 0 || length > _buffer.Length)
            {
                throw new InvalidOperationException("TurboJPEG compression failed");
            }

            return _buffer.AsSpan(0, (int)length).ToArray();
        }
    }

    /// <inheritdoc />
    protected override bool ReleaseHandle() => Destroy(handle) == 0;

    /// <summary>新建压缩器。</summary>
    [LibraryImport("turbojpeg", EntryPoint = "tjInitCompress")]
    private static partial nint Init();

    /// <summary>获得 JPEG 长度上限。Windows 的 unsigned long 固定为 32 位。</summary>
    [LibraryImport("turbojpeg", EntryPoint = "tjBufSize")]
    private static partial uint BufferSize(int width, int height, int subsampling);

    /// <summary>压缩到调用方提供的固定缓冲。</summary>
    [LibraryImport("turbojpeg", EntryPoint = "tjCompress2")]
    private static partial int Compress(TurboJpegEncoder encoder, nint source, int width, int pitch, int height,
        int pixelFormat, ref nint output, ref uint length, int subsampling, int quality, int flags);

    /// <summary>销毁压缩器。</summary>
    [LibraryImport("turbojpeg", EntryPoint = "tjDestroy")]
    private static partial int Destroy(nint encoder);
}
