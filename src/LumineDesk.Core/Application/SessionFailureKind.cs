namespace LumineDesk.Core.Application;

/// <summary>
/// 会话失败的类别。界面按类别给出“发生了什么 + 怎么办”，不解析异常文本（设计 6.7）。
/// </summary>
public enum SessionFailureKind
{
    /// <summary>没有失败。</summary>
    None,

    /// <summary>连不上模型服务（连接被拒绝、DNS、超时等）。</summary>
    ServerUnreachable,

    /// <summary>服务拒绝访问（HTTP 401 / 403）。</summary>
    ServerUnauthorized,

    /// <summary>服务不兼容：/health 字段不符、返回内容无法识别，或地址指向的不是 Lumine2 服务。</summary>
    ServerIncompatible,

    /// <summary>服务正被其他客户端使用（HTTP 409 slot busy）。</summary>
    ServerBusy,

    /// <summary>服务返回了其他不可重试的错误。</summary>
    ServerError,

    /// <summary>开始前检查游戏窗口不通过（尺寸不受支持、已关闭等）。</summary>
    WindowInvalid,

    /// <summary>运行中游戏窗口关闭或尺寸变化。</summary>
    WindowLost,

    /// <summary>游戏离开前台超过等待时长。</summary>
    FocusTimeout,

    /// <summary>截图失败或长时间没有新画面。</summary>
    Capture,

    /// <summary>提示词或任务配置无效（如缺少 &lt;instruction&gt;）。</summary>
    Prompt,

    /// <summary>执行记录写入失败或跟不上。</summary>
    LogWriter,

    /// <summary>其他错误。</summary>
    Unknown,
}
