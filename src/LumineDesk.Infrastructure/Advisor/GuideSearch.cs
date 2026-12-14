using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>显式选择检索渠道。Auto 和联合模式在模型原生搜索无结果时继续 FreeResearch。</summary>
public sealed class GuideSearch(AdvisorHttp http, IFreeResearch? freeResearch = null) : IGuideSearch
{
    /// <summary>本机插件只在实际请求时启动。</summary>
    private readonly IFreeResearch _free = freeResearch ?? new FreeResearch();

    /// <inheritdoc />
    public Task<SiteResults> QuerySitesAsync(SupervisorSettings options, SiteQuery query, CancellationToken token)
        => new CommunitySearch(http).QueryAsync(options, query, token);

    /// <inheritdoc />
    public Task<GuideEngine[]> EnginesAsync(SupervisorSettings options, CancellationToken token) =>
        options.Enabled && options.SearchEnabled && options.Provider is SearchProvider.Auto or SearchProvider.FreeResearch or SearchProvider.Unified
            ? _free.EnginesAsync(token) : Task.FromResult(Array.Empty<GuideEngine>());

    /// <inheritdoc />
    public async Task<GuideSource[]> FindAsync(SupervisorSettings options, GuideRequest request, CancellationToken token)
    {
        if (!options.Enabled || !options.SearchEnabled || options.Provider is SearchProvider.Library or SearchProvider.Community) return [];
        token.ThrowIfCancellationRequested();
        if (!IsPublicQuery(request)) throw new ArgumentException("Invalid or private query");

        GuideSource[] Results(IEnumerable<GuideSource> hits, string via)
        {
            var valid = hits.Where(s => PublicUrl(s.Url)).DistinctBy(s => s.Url)
                .Select(s => s with { Via = via, Title = string.IsNullOrWhiteSpace(s.Title) ? new Uri(s.Url).Host : s.Title });
            return (request.Count is { } count ? valid.Take(count) : valid).ToArray();
        }

        if (request.Route is not null && (options.Provider != SearchProvider.Unified ||
            request.Route is not ("auto" or "free" or "custom" or "chat" or "responses") ||
            request.Engines is not null && request.Route is not ("auto" or "free")))
            throw new ArgumentException("Choose a configured search route.");
        if (request.Route is "chat" or "responses")
        {
            if (string.IsNullOrWhiteSpace(options.SearchModel)) throw new ArgumentException("Search model not configured.");
            var selected = options.Copy();
            selected.Model = options.SearchModel.Trim();
            return request.Route == "chat"
                ? Results(await LinkedSearchAsync(selected, request, token).ConfigureAwait(false), "ChatLink")
                : Results(await NativeAsync(selected, request, token).ConfigureAwait(false), "Native");
        }
        if (request.Engines is not null || request.Route == "free")
        {
            if (options.Provider is not (SearchProvider.Auto or SearchProvider.FreeResearch or SearchProvider.Unified))
                throw new ArgumentException("Explicit engines require FreeResearch.");
            return Results(await _free.SearchAsync(request, token).ConfigureAwait(false), "FreeResearch");
        }

        if (options.Provider == SearchProvider.Custom || request.Route == "custom")
            return Results(await CustomAsync(options.SearchUrl, request, token).ConfigureAwait(false), "Custom");

        if (options.Provider is SearchProvider.Auto or SearchProvider.Unified)
        {
            try
            {
                var native = Results(await NativeAsync(options, request, token).ConfigureAwait(false), "Native");
                if (native.Length > 0) return native;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or
                       TaskCanceledException or JsonException or NotSupportedException or InvalidOperationException or
                       FormatException or ArgumentException)
            {
                // HTTP 成功但没有检索调用或可核查引用，也视为该网关不提供原生检索。
            }
        }
        else if (options.Provider != SearchProvider.FreeResearch)
            throw new ArgumentException("Unknown search provider");

        token.ThrowIfCancellationRequested();
        return Results(await _free.SearchAsync(request, token).ConfigureAwait(false), "FreeResearch");
    }

    /// <inheritdoc />
    public async Task<string> FetchAsync(SupervisorSettings options, GuideSource source, int offset, int? maxCharacters,
        CancellationToken token) =>
        (await ReadPageAsync(options, source, offset, maxCharacters, token).ConfigureAwait(false)).Body;

    /// <inheritdoc />
    public Task<GuidePage> ReadPageAsync(SupervisorSettings options, GuideSource source, int offset, int? maxCharacters,
        CancellationToken token)
    {
        if (!options.Enabled || !options.SearchEnabled || options.Provider is not (SearchProvider.Auto or SearchProvider.FreeResearch or SearchProvider.Unified) ||
            !Fetchable(source) || offset < 0 || maxCharacters is <= 0)
            throw new ArgumentException("Invalid fetch");
        return _free.ReadPageAsync(source.Url, offset, maxCharacters, token);
    }

    /// <summary>本轮检索和本地复用的公开来源共用相同的地址校验。</summary>
    internal static bool Fetchable(GuideSource source) =>
        source.Via is "FreeResearch" or "FreeResearchCache" or "Native" or "ChatLink" or "Custom" && PublicUrl(source.Url);

    /// <summary>验证公开检索参数，不限制搜索词长度和自然语言标点。</summary>
    public static bool IsPublicQuery(GuideRequest request) =>
        !string.IsNullOrWhiteSpace(request.Query) && request.Count is not <= 0 && request.Page is not <= 0 &&
        (request.Engines is null || (request.Engines.Length > 0 && request.Engines.All(id =>
            !string.IsNullOrWhiteSpace(id) && Regex.IsMatch(id, @"\A[a-z][a-z0-9_-]*\z")))) &&
        !Regex.IsMatch(request.Query + " " + request.Objective,
            @"(?i)https?://|www\.|[\w.+-]+@[\w.-]+|\b(?:uid|token|password|bearer)\b|api[_ -]?key|\bsk-|账号|密码|密钥|\d{5,}");

    /// <summary>不把凭据、本地目标或非网页协议当成可浏览的结果。</summary>
    internal static bool PublicUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var link) && link.Scheme is "http" or "https" &&
        link.HostNameType == UriHostNameType.Dns && link.Host.Contains('.') && !link.IsLoopback &&
        !link.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) && link.UserInfo.Length == 0;

    /// <summary>网关必须返回已完成的实际检索与 URL 注释，仅 HTTP 成功不代表联网。</summary>
    private async Task<List<GuideSource>> NativeAsync(SupervisorSettings settings, GuideRequest query, CancellationToken token)
    {
        var payload = new
        {
            model = settings.Model.Trim(), store = false,
            tools = new[] { new { type = "web_search" } },
            include = new[] { "web_search_call.action.sources" },
            input = "Search for public gameplay guides and cite each source with a URL. " +
                (query.Count is { } count ? $"Requested number of sources: {count}. " : "") +
                query.Query + " " + query.Objective,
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

                    if (line is not null || note["title"] is not null)
                    {
                        results.Add(new(note["title"]?.ToString() ?? "", url, Regex.Replace(line ?? "", @"https?://\S+", "").Trim()));
                    }
                }
            }
        }

        // 部分 Responses 网关只在完成的工具调用中提供来源。优先保留上面含正文的引用。
        foreach (var call in output.OfType<JsonObject>().Where(n => n["type"]?.ToString() == "web_search_call"
                     && n["status"]?.ToString() == "completed"))
        {
            if (call["action"] is not JsonObject action) continue;
            if (action["sources"] is JsonArray sources)
                foreach (var item in sources.OfType<JsonObject>())
                    if (item["url"]?.ToString() is { } url)
                        results.Add(new(item["title"]?.ToString() ?? "", url, item["snippet"]?.ToString() ?? ""));
            if (action["type"]?.ToString() == "open_page" && action["url"]?.ToString() is { } page)
                results.Add(new("", page, ""));
        }
        return results;
    }

    /// <summary>非流式检索模型可返回 Markdown 链接。只列为待核对的线索，不把生成的回答视为网页原文。</summary>
    private async Task<List<GuideSource>> LinkedSearchAsync(SupervisorSettings settings, GuideRequest query,
        CancellationToken token)
    {
        var count = query.Count is { } n ? $"Up to {n} sources." : "";
        var question = $"Find public game guides. Return one [page title](https://...) link per line. {count}\n" +
                       query.Query + "\n" + query.Objective;
        var raw = await http.ModelAsync(settings, "chat/completions", new
        {
            model = settings.Model, stream = false, messages = new[] { new { role = "user", content = question } },
        }, token).ConfigureAwait(false);
        var text = JsonNode.Parse(raw)?["choices"]?[0]?["message"]?["content"]?.ToString() ?? "";
        var links = Regex.Matches(text, @"\[([^\]\r\n]*)\]\((https?://[^\s<>()]+)\)",
            RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
        return links.Select(match => new GuideSource(match.Groups[1].Value, match.Groups[2].Value, "")).ToList();
    }

    /// <summary>按模型请求翻页；服务没有更多唯一结果、未指定条数或达到请求条数时返回。</summary>
    private async Task<List<GuideSource>> CustomAsync(string url, GuideRequest request, CancellationToken token)
    {
        if (!SupervisorSettings.ValidEndpoint(url)) throw new ArgumentException("Invalid search URL");
        var hits = new List<GuideSource>();
        var seen = new HashSet<string>();
        var page = request.Page ?? 1;
        do
        {
            token.ThrowIfCancellationRequested();
            var endpoint = url.Trim() + (url.Contains('?') ? "&" : "?") +
                $"format=json&pageno={page}&q=" + Uri.EscapeDataString(request.Query);
            if (request.Count is { } count) endpoint += $"&count={count - hits.Count}";
            var raw = await http.SendAsync(new(HttpMethod.Get, endpoint), null, token).ConfigureAwait(false);
            var root = JsonNode.Parse(raw);
            var results = root as JsonArray ?? root?["results"] as JsonArray ?? root?["items"] as JsonArray
                ?? throw new JsonException("Expected a JSON array or results/items");
            var previous = hits.Count;
            foreach (var item in results.OfType<JsonObject>())
            {
                var link = item["url"]?.ToString() ?? item["link"]?.ToString() ?? "";
                if (PublicUrl(link) && seen.Add(link))
                    hits.Add(new(item["title"]?.ToString() ?? "", link, item["content"]?.ToString() ?? item["snippet"]?.ToString() ?? item["description"]?.ToString() ?? ""));
            }

            if (previous == hits.Count || page == int.MaxValue) break;
            page++;
        } while (request.Count is { } wanted && hits.Count < wanted);
        return hits;
    }
}
