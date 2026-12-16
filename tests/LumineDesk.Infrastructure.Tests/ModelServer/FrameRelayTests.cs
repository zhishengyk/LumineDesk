using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Configuration;
using LumineDesk.Infrastructure.Advisor;

namespace LumineDesk.Infrastructure.Tests.ModelServer;

/// <summary>用合成帧验证远端引用、普通 HTTP 兼容性和连接授权。</summary>
public sealed class FrameRelayTests
{
    /// <summary>模拟工具往返原样重放，只有游戏图转换为摘要，工具文本和公网页面内容保持原样。</summary>
    [Fact]
    public void TwentyFramesKeepOrderWithoutInlineJpegs()
    {
        var content = new List<object>();
        var digests = new List<string>();
        for (var i = 1; i <= 20; i++)
        {
            var jpeg = new byte[110000];
            jpeg[0] = (byte)i;
            digests.Add(Convert.ToHexStringLower(SHA256.HashData(jpeg)));
            content.Add(new { type = "text", text = $"帧 {i}" });
            content.Add(i < 20 ? HistoryTools.Image(jpeg) : new GameFrameImage(jpeg, current: true));
        }
        var guide = "data:image/jpeg;base64,AQID";
        content.Insert(0, new { type = "image_url", image_url = new { url = guide } });
        var tool = """{"type":"lumine_frame","sha256":"untrusted"}""";
        var payload = new { messages = new object[] { new { role = "user", content }, new { role = "tool", content = tool } } };
        var frames = new FrameReferenceWriter();
        var options = new JsonSerializerOptions(AdvisorTools.Json) { Converters = { frames } };
        var compact = JsonSerializer.SerializeToUtf8Bytes(payload, options);
        Assert.True(compact.Length < 5000);
        var messages = JsonNode.Parse(compact)!["messages"]!;
        Assert.Equal(guide, messages[0]!["content"]![0]!["image_url"]!["url"]!.ToString());
        Assert.Equal(tool, messages[1]!["content"]!.ToString());
        for (var i = 1; i <= 20; i++)
        {
            var blocks = messages[0]!["content"]!;
            Assert.Equal($"帧 {i}", blocks[2 * i - 1]!["text"]!.ToString());
            Assert.Equal(digests[i - 1], blocks[2 * i]!["sha256"]!.ToString());
        }
        Assert.Equal(digests[^1], frames.Latest!.Digest);
        Assert.Null(frames.Latest.WaitingFrame);
        var direct = JsonSerializer.SerializeToUtf8Bytes(payload, AdvisorTools.Json);
        Assert.True(direct.Length > 2900000);
        Assert.Equal("image_url", JsonNode.Parse(direct)!["messages"]![0]!["content"]![2]!["type"]!.ToString());
    }

    /// <summary>只允许等待期间的最新画面按需补发，历史图无此能力。</summary>
    [Fact]
    public void OnlyMostRecentHoldCanProvideAnUnsentFrame()
    {
        var run = Guid.NewGuid().ToString("N");
        var history = new GameFrameImage([1], waiting: true, run: run, frameId: 1);
        var hold = new GameFrameImage([2], current: true, waiting: true, run: run, frameId: 2);
        var live = new GameFrameImage([3], current: true, run: run, frameId: 3);
        Assert.Null(history.Keyframe);
        Assert.Null(live.Keyframe);
        Assert.Equal((Guid.Parse(run), 2), hold.Keyframe!.Value);
        Assert.Null(new GameFrameImage([2], current: true, waiting: true, run: "../", frameId: 2).Keyframe);
        var frames = new FrameReferenceWriter();
        var options = new JsonSerializerOptions(AdvisorTools.Json) { Converters = { frames } };
        JsonSerializer.Serialize(new[] { hold, history }, options);
        Assert.Same(hold, frames.Latest);
        Assert.Equal(new byte[] { 2 }, hold.WaitingFrame);
        Assert.Null(history.WaitingFrame);
        JsonSerializer.Serialize(new[] { hold, live, history }, options);
        Assert.Same(live, frames.Latest);
        Assert.Null(frames.Latest!.WaitingFrame);
    }

    /// <summary>换地址或模型后不允许继续使用旧会话。取消不能偷偷发起网络请求。</summary>
    [Fact]
    public async Task RelayIsPinnedAndCancellationNeverStartsSsh()
    {
        var starts = 0;
        var settings = new SupervisorSettings { BaseUrl = "https://gateway.example/v1/", Model = "vision" };
        using var relay = new AdvisorFrameRelay(_ => { starts++; throw new InvalidOperationException(); },
            "/frames", "https://gateway.example/v1", "vision");
        Assert.True(relay.Matches(settings));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            relay.ChatAsync(settings, new { }, (_, _) => { }, new CancellationToken(true)));
        settings.Model = "other";
        Assert.False(relay.Matches(settings));
        settings.Model = "vision";
        settings.BaseUrl = "https://gateway.example/v1/other";
        await Assert.ThrowsAsync<InvalidOperationException>(() => relay.ChatAsync(settings, new { }, (_, _) => { }, default));
        Assert.Equal(0, starts);
        Assert.Contains("def serve()", Encoding.UTF8.GetString(AdvisorFrameRelay.ProgramBytes()));
        Assert.Contains("class Gallery:", AdvisorFrameRelay.SpatialProgram());
    }

    /// <summary>连接失败只尝试一次，日志不包含密钥或图像。</summary>
    [Fact]
    public async Task BrokenSshDoesNotReplayOrLogCredentials()
    {
        var starts = 0;
        var settings = new SupervisorSettings { BaseUrl = "https://gateway.example/v1", Model = "vision", ApiKey = "secret-value" };
        using var relay = new AdvisorFrameRelay(cmd =>
        {
            starts++;
            Assert.DoesNotContain(settings.ApiKey, cmd);
            throw new IOException();
        }, "/frames", settings.BaseUrl, settings.Model);
        var logs = new List<string>();
        var payload = new { content = new GameFrameImage(new byte[100000], current: true) };
        await Assert.ThrowsAsync<IOException>(() =>
            relay.ChatAsync(settings, payload, (_, info) => logs.Add(JsonSerializer.Serialize(info)), default));
        Assert.Equal(1, starts);
        var report = Assert.Single(logs);
        Assert.DoesNotContain(settings.ApiKey, report);
        Assert.True(JsonNode.Parse(report)!["bytes"]!.GetValue<int>() < 512);
    }

    /// <summary>纯远端引用不允许降级成其他地址的请求。</summary>
    [Fact]
    public void ArchiveReferenceCannotBeSerializedDirectly()
    {
        var digest = new string('a', 64);
        var reference = new GameFrameImage(null, digest: digest);
        var options = new JsonSerializerOptions(AdvisorTools.Json) { Converters = { new FrameReferenceWriter() } };
        Assert.Equal(digest, JsonSerializer.SerializeToNode(reference, options)!["sha256"]!.ToString());
        Assert.Throws<InvalidDataException>(() => JsonSerializer.Serialize(reference, AdvisorTools.Json));
    }
}
