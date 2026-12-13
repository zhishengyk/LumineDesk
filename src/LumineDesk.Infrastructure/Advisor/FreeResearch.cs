using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>DeepSeek Harness 插件的公开搜索与正文接口。调用方不传任何模型连接信息。</summary>
public interface IFreeResearch
{
    /// <summary>返回插件给出的来源与摘录。</summary>
    Task<GuideSource[]> SearchAsync(GuideRequest request, CancellationToken token);

    /// <summary>读取此前检索到的页面。</summary>
    Task<string> FetchAsync(string url, int offset, int? length, CancellationToken token);
}

/// <summary>调用本机安装的 dsh-free-search MCP 实现。参数只通过标准输入交接。</summary>
internal sealed class FreeResearch : IFreeResearch
{
    /// <summary>使用插件结构化导出，避免从 Markdown 反解标题、URL 与正文。没有独立的决策逻辑。</summary>
    private const string Bridge = """
        import { pathToFileURL } from 'node:url';
        import { readFileSync } from 'node:fs';
        const api = await import(pathToFileURL(process.argv[1]).href);
        const task = JSON.parse(readFileSync(0, 'utf8'));
        const write = data => process.stdout.write(JSON.stringify(data) + '\n', () => process.exit(0));
        if (task.url) {
          const args = { url: task.url };
          if (task.length != null) args.max_chars = task.offset + task.length;
          else if (task.offset) args.max_chars = Number.MAX_SAFE_INTEGER;
          const result = await api.fetchWeb(args);
          write(result.slice(task.offset, task.length == null ? undefined : task.offset + task.length));
        } else {
          const sources = new Map();
          const add = hit => {
            if (hit?.url && !sources.has(hit.url)) sources.set(hit.url, {
              title: hit.title || hit.url, url: hit.url, snippet: hit.snippet || hit.description || ''
            });
          };
          if (task.depth != null || task.count == null) {
            try {
              const question = task.objective ? task.query + ' ' + task.objective : task.query;
              const result = await api.researchWeb({ question, depth: task.depth ?? undefined });
              for (const hit of result.sources ?? []) add(hit);
              for (const doc of result.documents ?? []) {
                add(doc);
                if (sources.has(doc.url) && doc.content) sources.get(doc.url).snippet += '\n' + doc.content;
              }
            } catch { /* 下方仍可用插件的免密钥多引擎检索。 */ }
          }
          if (!sources.size || (task.count && sources.size < task.count)) {
            try {
              const more = await api.multiSearchWeb({
                query: task.query, max_results: task.count ?? undefined, engines: ['exa','tavily','anysearch']
              });
              for (const hit of more.sources ?? []) add(hit);
            } catch (e) { if (!sources.size) throw e; }
          }
          write([...sources.values()]);
        }
        """;

    /// <inheritdoc />
    public Task<GuideSource[]> SearchAsync(GuideRequest request, CancellationToken token) =>
        CallAsync<GuideSource[]>(new { request.Query, request.Count, request.Depth, request.Objective }, token);

    /// <inheritdoc />
    public Task<string> FetchAsync(string url, int offset, int? length, CancellationToken token) =>
        CallAsync<string>(new { url, offset, length }, token);

    /// <summary>只使用已安装的插件，不在线下载或向子进程继承网关密钥、开发环境参数与浏览器授权。</summary>
    private static async Task<T> CallAsync<T>(object data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = Environment.GetEnvironmentVariable("DSH_FREE_SEARCH_DIR") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".dsh", "profiles", "desktop", "node_modules", "dsh-free-search");
        var module = Path.Combine(root, "lib", "mcp_server.js");
        var node = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        if (!File.Exists(module) || !File.Exists(node))
            throw new NotSupportedException("FreeResearch requires Node.js and dsh-free-search");

        var start = new ProcessStartInfo(node)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("--input-type=module");
        start.ArgumentList.Add("--eval");
        start.ArgumentList.Add(Bridge);
        start.ArgumentList.Add(module);
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "windir", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "ProgramFiles" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        start.Environment["MCP_BROWSER_FETCH"] = "0";
        // 仅使用系统已启用的本机代理，无代理时保持 Node 默认网络行为。
        var proxy = HttpClient.DefaultProxy.GetProxy(new Uri("https://duckduckgo.com"));
        if (proxy is { IsLoopback: true, Scheme: "http" or "https", UserInfo: "" })
        {
            start.Environment["NODE_USE_ENV_PROXY"] = "1";
            start.Environment["HTTPS_PROXY"] = start.Environment["HTTP_PROXY"] = proxy.GetLeftPart(UriPartial.Authority);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start FreeResearch");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(data, JsonSerializerOptions.Web).AsMemory(), token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidOperationException("FreeResearch did not complete");
            return JsonSerializer.Deserialize<T>(await output.ConfigureAwait(false), JsonSerializerOptions.Web)
                ?? throw new JsonException("Missing FreeResearch response");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* 进程刚退出。 */ }
            }
        }
    }
}
