using System.Diagnostics;
using System.Net;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>按请求分段写入已编码的 JSON，让共用上行链路的实时控制流仍有机会及时发送。</summary>
internal sealed class PacedJsonContent(byte[] bytes, int kibPerSecond) : HttpContent
{
    /// <summary>请求体大小已知，继续使用 Content-Length。</summary>
    protected override bool TryComputeLength(out long length)
    {
        length = bytes.Length;
        return true;
    }

    /// <summary>兼容未传入取消令牌的 HTTP 处理器。</summary>
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    /// <summary>每段约占 25 毫秒的发送预算，扣除本段实际写入时间。拥堵期间的空闲配额不累积。</summary>
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(kibPerSecond);
        var rate = 1024L * kibPerSecond;
        var chunk = (int)Math.Min(bytes.Length, Math.Max(1024L, rate / 40));
        for (var offset = 0; offset < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            var size = Math.Min(chunk, bytes.Length - offset);
            var start = Stopwatch.GetTimestamp();
            await stream.WriteAsync(bytes.AsMemory(offset, size), token).ConfigureAwait(false);
            offset += size;
            if (offset == bytes.Length) break;
            var remaining = TimeSpan.FromSeconds((double)size / rate) - Stopwatch.GetElapsedTime(start);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token).ConfigureAwait(false);
        }
    }
}
