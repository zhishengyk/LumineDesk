using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>仅标记客户端生成的游戏图。普通 HTTP 序列化仍输出原始 JPEG，网页图片和文字不经过这里。</summary>
internal sealed class GameFrameImage(byte[]? jpeg, bool current = false, bool waiting = false, string? digest = null,
    bool intervention = false, string? run = null, int frameId = 0)
{
    /// <summary>原始编码结果只在需要时计算一次摘要，工具往返重用该值。</summary>
    private string? _digest = digest;

    /// <summary>与归档清单一致的小写 SHA-256。</summary>
    internal string Digest => _digest ??= Convert.ToHexStringLower(SHA256.HashData(jpeg ?? throw new InvalidDataException()));

    /// <summary>实时观察或工具刷新产生的画面。</summary>
    internal bool Current => current;

    /// <summary>仅客户端本身产生的单步干预截图可以更新远端核验预览。</summary>
    internal bool Intervention => intervention;

    /// <summary>暂停推理时的实时帧可能从未传到动作服务。历史回看没有补传权限。</summary>
    internal byte[]? WaitingFrame => current && waiting ? jpeg : null;

    /// <summary>只给本机暂停时采集的实时图附加归档坐标，禁止从模型参数构造写入位置。</summary>
    internal (Guid Run, int Frame)? Keyframe => WaitingFrame is not null && frameId > 0 &&
        Guid.TryParseExact(run, "N", out var id) && id != Guid.Empty ? (id, frameId) : null;

    /// <summary>标准多模态内容类型。</summary>
    [JsonPropertyName("type")]
    public string Type => "image_url";

    /// <summary>普通安装按原协议内联图片，纯远端引用禁止通过普通 HTTP 发送。</summary>
    [JsonPropertyName("image_url")]
    public object ImageUrl => new { url = "data:image/jpeg;base64," +
        Convert.ToBase64String(jpeg ?? throw new InvalidDataException("Remote image requires frame relay")) };
}

/// <summary>只在一份 SSH 请求中替换有类型的帧，不解析外部文本，也不消费攻略图。</summary>
internal sealed class FrameReferenceWriter : JsonConverter<GameFrameImage>
{
    /// <summary>本次请求最晚一次实时观察，供核对远端缺帧通知。</summary>
    internal GameFrameImage? Latest { get; private set; }

    /// <summary>引用只供发送，禁止从模型内容反序列化。</summary>
    public override GameFrameImage Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    /// <summary>保留图文顺序，既不创建 Base64 字符串，也不对 JPEG 解码。</summary>
    public override void Write(Utf8JsonWriter writer, GameFrameImage frame, JsonSerializerOptions options)
    {
        if (frame.Current) Latest = frame;
        writer.WriteStartObject();
        writer.WriteString("type", "lumine_frame");
        writer.WriteString("sha256", frame.Digest);
        if (frame.Current) writer.WriteBoolean("current", true);
        if (frame.Intervention) writer.WriteBoolean("intervention", true);
        if (frame.WaitingFrame is not null) writer.WriteBoolean("waiting", true);
        if (frame.Keyframe is { } key)
        {
            writer.WriteString("run", key.Run.ToString("N"));
            writer.WriteNumber("frameId", key.Frame);
        }
        writer.WriteEndObject();
    }
}
