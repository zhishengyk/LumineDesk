namespace LumineDesk.Core.Configuration;

/// <summary>可选的多模态任务助手，独立于实时动作模型。</summary>
public sealed class SupervisorSettings
{
    /// <summary>启用观察、规划、停滞检测、纠偏与记忆。</summary>
    public bool Enabled { get; set; }

    /// <summary>兼容 Chat Completions 的 API 根地址。</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>仅用于所选模型服务的密钥，写盘时加密。</summary>
    public string? ApiKey { get; set; }

    /// <summary>视觉模型名。</summary>
    public string Model { get; set; } = "";

    /// <summary>允许发送公开的任务检索词。</summary>
    public bool SearchEnabled { get; set; }

    /// <summary>由用户明确选择搜索服务，不自动将请求转给第三方。</summary>
    public SearchProvider Provider { get; set; }

    /// <summary>独立 SearXNG 实例的搜索地址。</summary>
    public string SearchUrl { get; set; } = "";

    /// <summary>为后台工作者冻结当前值。</summary>
    public SupervisorSettings Copy() => (SupervisorSettings)MemberwiseClone();

    /// <summary>基本配置是否足以创建请求。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Ready => !string.IsNullOrWhiteSpace(Model) && ValidEndpoint(BaseUrl);

    /// <summary>限制为没有内嵌凭据和查询参数的 HTTP 服务。</summary>
    public static bool ValidEndpoint(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
        && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "";
}

/// <summary>搜索模式。选择前不进行任何外部探测。</summary>
public enum SearchProvider
{
    /// <summary>当前网关的 Responses 搜索工具。</summary>
    Native,
    /// <summary>Exa 托管的 MCP 搜索。</summary>
    Exa,
    /// <summary>用户提供的 SearXNG JSON 服务。</summary>
    SearXng,
}
