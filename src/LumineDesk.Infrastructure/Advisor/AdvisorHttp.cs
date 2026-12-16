using System.Net.Http.Headers;
using System.Text.Json;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>助手专用的限时 HTTP 客户端，禁用重定向且不共享默认凭据。</summary>
public sealed class AdvisorHttp : IDisposable
{
    /// <summary>按目的地主机复用连接。</summary>
    private readonly HttpClient _client;

    /// <summary>深度推理和普通请求共用连接池，各自的超时独立，避免影响搜索和配图。</summary>
    private readonly HttpClient _maxEffortClient;

    /// <summary>给一次深度推理留出四分钟，诊断还可用剩余时间查资料或交还输入。</summary>
    internal const int MaxEffortSeconds = 240;

    /// <summary>仅明确指定最高思考强度时启用较长的模型等待时限。</summary>
    internal static bool UsesMaxEffort(SupervisorSettings settings) => settings.ReasoningEffort?.Trim() == "max";

    /// <summary>助手直连和中继使用相同的模型等待时限，其他强度沿用原设置。</summary>
    internal static int ChatTimeoutSeconds(SupervisorSettings settings) =>
        UsesMaxEffort(settings) ? MaxEffortSeconds : 100;

    /// <summary>允许用离线处理器验证请求形状。</summary>
    public AdvisorHttp(HttpMessageHandler? handler = null)
    {
        handler ??= new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        _client = new HttpClient(handler);
        _maxEffortClient = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(MaxEffortSeconds) };
    }

    /// <summary>仅给用户配置的模型服务添加认证，搜索引擎永远不接收模型密钥。</summary>
    internal Task<string> ModelAsync(SupervisorSettings settings, string path, object payload, CancellationToken token,
        Action<int>? reportSize = null, bool maxEffort = false)
    {
        if (!settings.Ready)
        {
            throw new ArgumentException("Invalid API configuration");
        }

        // 只在 application/json 请求中使用。避免中文和 Base64 加号额外转义及整份 UTF-16 中间字符串。
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, AdvisorTools.Json);
        reportSize?.Invoke(bytes.Length);
        HttpContent body = settings.UploadKibPerSecond > 0
            ? new PacedJsonContent(bytes, settings.UploadKibPerSecond) : new ByteArrayContent(bytes);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json", "utf-8");
        return SendAsync(new HttpRequestMessage(HttpMethod.Post, settings.BaseUrl.Trim().TrimEnd('/') + "/" + path)
        {
            Content = body,
        }, settings.ApiKey, token, maxEffort);
    }

    /// <summary>仅取站点适配器核准的公开配图，按文件标识校验格式，不附带模型认证。</summary>
    internal async Task<GuideImage> SiteImageAsync(Uri address, CancellationToken token)
    {
        using var response = await _client.GetAsync(address, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var image = new GuideImage(response.Content.Headers.ContentType?.MediaType ?? "",
            await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        if (!FreeResearch.ValidImage(image)) throw new InvalidOperationException("Unsupported guide image");
        return image;
    }

    /// <summary>不记录请求内容、凭据和可能含有私有字段的响应正文。</summary>
    internal async Task<string> SendAsync(HttpRequestMessage message, string? apiKey, CancellationToken token,
        bool maxEffort = false)
    {
        using (message)
        {
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            }

            var client = maxEffort ? _maxEffortClient : _client;
            using var response = await client.SendAsync(message, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _maxEffortClient.Dispose();
        _client.Dispose();
    }
}
