using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>三种互斥的检索渠道。用户未选择的服务不接收请求。</summary>
public sealed class GuideSearch(AdvisorHttp http) : IGuideSearch
{
    /// <inheritdoc />
    public async Task<GuideSource[]> FindAsync(SupervisorSettings options, string query, CancellationToken token)
    {
        if (!options.Enabled || !options.SearchEnabled || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var results = options.Provider switch
        {
            SearchProvider.Exa => await ExaAsync(query, token).ConfigureAwait(false),
            SearchProvider.SearXng => await SearXngAsync(options.SearchUrl, query, token).ConfigureAwait(false),
            SearchProvider.Native => await NativeAsync(options, query, token).ConfigureAwait(false),
            _ => throw new ArgumentException("Unknown search provider"),
        };

        return results.Where(source => source.Url.Length <= 1024 && source.Snippet.Length > 10 &&
                Uri.TryCreate(source.Url, UriKind.Absolute, out var link) && link.Scheme is "http" or "https" &&
                !link.IsLoopback && link.UserInfo.Length == 0)
            .DistinctBy(source => source.Url).Take(6)
            .Select(source => source with
            {
                Title = string.IsNullOrWhiteSpace(source.Title) ? new Uri(source.Url).Host : Limit(source.Title, 110),
                Snippet = Limit(source.Snippet, 600),
            }).ToArray();
    }

    /// <summary>限制页面摘要进入观察模型的长度。</summary>
    private static string Limit(string text, int max) => text.Length > max ? text[..max] : text;

    /// <summary>网关必须返回已完成的实际检索与 URL 注释，仅 HTTP 成功不代表联网。</summary>
    private async Task<List<GuideSource>> NativeAsync(SupervisorSettings settings, string query, CancellationToken token)
    {
        var payload = new
        {
            model = settings.Model.Trim(), store = false,
            tools = new[] { new { type = "web_search" } },
            input = "Search public gameplay guides for these terms. Cite two independent URLs, one fact per line. " + query,
        };
        var raw = await http.ModelAsync(settings, "responses", payload, token).ConfigureAwait(false);
        var output = JsonNode.Parse(raw)?["output"]?.AsArray() ?? throw new JsonException();
        if (!output.Any(item => item?["type"]?.ToString() == "web_search_call" && item["status"]?.ToString() == "completed"))
        {
            throw new NotSupportedException("No completed web search");
        }

        var results = new List<GuideSource>();
        foreach (var item in output.OfType<JsonObject>().Where(x => x["type"]?.ToString() == "message"))
        {
            foreach (var part in (item["content"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var lines = part["text"]?.ToString().Split('\n') ?? [];
                foreach (var note in (part["annotations"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (note["type"]?.ToString() != "url_citation" || note["url"]?.ToString() is not { } url)
                    {
                        continue;
                    }

                    var line = lines.FirstOrDefault(line => line.Contains(url, StringComparison.Ordinal));
                    if (line is null && note["start_index"]?.GetValue<int>() is int start)
                    {
                        var text = part["text"]?.ToString() ?? "";
                        line = text[..Math.Clamp(start, 0, text.Length)].TrimEnd().Split('\n').Last();
                    }

                    if (line is not null)
                    {
                        results.Add(new(note["title"]?.ToString() ?? "", url, Regex.Replace(line, @"https?://\S+", "").Trim()));
                    }
                }
            }
        }

        return results;
    }

    /// <summary>用户指定的独立搜索服务，仅发送关键词和返回格式。</summary>
    private async Task<List<GuideSource>> SearXngAsync(string url, string query, CancellationToken token)
    {
        if (!SupervisorSettings.ValidEndpoint(url))
        {
            throw new ArgumentException("Invalid search URL");
        }

        var request = new HttpRequestMessage(HttpMethod.Get, url.Trim() + "?format=json&q=" + Uri.EscapeDataString(query));
        var raw = await http.SendAsync(request, null, token).ConfigureAwait(false);
        var hits = JsonNode.Parse(raw)?["results"]?.AsArray() ?? throw new JsonException();
        return hits.OfType<JsonObject>().Select(item => new GuideSource(item["title"]?.ToString() ?? "",
            item["url"]?.ToString() ?? "", item["content"]?.ToString() ?? "")).ToList();
    }

    /// <summary>调用 Exa 的公开 MCP 工具，兼容 JSON 和 SSE 响应。只读取结果中的标题、链接和摘录。</summary>
    private async Task<List<GuideSource>> ExaAsync(string query, CancellationToken token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://mcp.exa.ai/mcp")
        {
            Content = AdvisorHttp.Json(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "web_search_exa", arguments = new { query, numResults = 6 } },
            }),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        var raw = await http.SendAsync(request, null, token).ConfigureAwait(false);
        var messages = raw.TrimStart().StartsWith('{') ? [raw] :
            raw.Split('\n').Where(line => line.StartsWith("data:", StringComparison.Ordinal)).Select(line => line[5..]);
        var hits = new List<GuideSource>();
        foreach (var message in messages)
        {
            if (JsonNode.Parse(message)?["result"] is not JsonObject result)
            {
                continue;
            }

            if (result["isError"]?.GetValue<bool>() == true)
            {
                throw new JsonException("Search tool failed");
            }

            foreach (var part in (result["content"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var text = part["text"]?.ToString().Replace("\r", "") ?? "";
                foreach (var block in Regex.Split(text, @"(?m)^Title: ").Skip(1))
                {
                    var lines = block.Split('\n');
                    var url = lines.FirstOrDefault(line => line.StartsWith("URL: ", StringComparison.Ordinal));
                    if (url is not null)
                    {
                        var snippet = string.Join(" ", lines.Skip(2).Where(line => !line.StartsWith("Published:") &&
                            !line.StartsWith("Author:") && line != "Highlights:")).Trim();
                        hits.Add(new(lines[0], url[5..].Trim(), snippet));
                    }
                }
            }
        }

        return hits;
    }
}
