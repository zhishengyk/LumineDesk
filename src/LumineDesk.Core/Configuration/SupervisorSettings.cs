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

    /// <summary>助手聊天接口的 reasoning_effort 参数。留空时不发送，沿用服务默认值。</summary>
    public string ReasoningEffort { get; set; } = "";

    /// <summary>每个助手 API 请求的上传速率，单位 KiB/s。零表示不限速，不影响实时模型。</summary>
    public int UploadKibPerSecond { get; set; }

    /// <summary>允许按指定来源检索攻略。</summary>
    public bool SearchEnabled { get; set; }

    /// <summary>允许模型明确请求一段无输入时间，默认关闭。</summary>
    public bool AllowTimedWait { get; set; }

    /// <summary>允许受阻时由任务助手逐步操作，需同时开启暂停权限。默认关闭。</summary>
    public bool AllowIntervention { get; set; }

    /// <summary>仅在已配置受信远端组图和视觉模型时使用地点回忆。</summary>
    public bool SpatialMemory { get; set; } = true;

    /// <summary>默认使用模型原生搜索，失败时转入本机 FreeResearch。</summary>
    public SearchProvider Provider { get; set; }

    /// <summary>用户自定义的 JSON 搜索接口地址。</summary>
    public string SearchUrl { get; set; } = "";

    /// <summary>联合模式下可选的同网关检索模型。只接收公开的检索词，不接收游戏画面。</summary>
    public string SearchModel { get; set; } = "";

    /// <summary>站内直查的 BWIKI 项目短名，留空不使用该站。</summary>
    public string WikiProject { get; set; } = "";

    /// <summary>米游社公开社区的数字游戏编号，留空不使用该站。</summary>
    public string ForumGameId { get; set; } = "";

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

/// <summary>与界面顺序一致，单独的总开关控制是否检索。</summary>
public enum SearchProvider
{
    /// <summary>模型原生搜索不可用时交给 FreeResearch。</summary>
    Auto,
    /// <summary>直接使用 DeepSeek Harness 的免费搜索插件。</summary>
    FreeResearch,
    /// <summary>只使用用户提供的 JSON 搜索服务。</summary>
    Custom,
    /// <summary>仅从本机当前游戏的资料库检索。</summary>
    Library,
    /// <summary>仅按需查询已设置的攻略站，不访问本地资料。</summary>
    Community,
    /// <summary>同时提供站内工具和 Auto 网页工具，来源与检索次序由助手选择。</summary>
    Unified,
}
