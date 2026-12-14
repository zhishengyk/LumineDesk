using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>仅访问选定站点的匿名接口。单次查询中的页面不加入搜索历史或资料库。</summary>
internal sealed class CommunitySearch(AdvisorHttp http)
{
    /// <summary>按任务原文查词条，用词条关联的系列名补全社区检索词。各站失败相互独立。</summary>
    internal async Task<SiteResults> QueryAsync(SupervisorSettings options, SiteQuery request, CancellationToken token)
    {
        if (!options.Enabled || !options.SearchEnabled || options.Provider is not (SearchProvider.Community or SearchProvider.Unified))
            throw new InvalidOperationException("Live guides disabled");
        token.ThrowIfCancellationRequested();
        var site = request.Site ?? "auto";
        var step = request.StepText?.Trim() ?? "";
        var query = request.Query?.Trim() ?? "";
        var page = request.Page ?? 1;
        if (site is not ("auto" or "bwiki" or "miyoushe") || page < 1 || request.Count <= 0 ||
            step.Length + query.Length == 0 || !GuideSearch.IsPublicQuery(new(step + " " + query)))
            throw new ArgumentException("Expected public game terms and a valid site");
        var label = step.Length > 0 ? step : query;
        var wiki = options.WikiProject?.Trim() ?? "";
        var game = options.ForumGameId?.Trim() ?? "";
        var articles = new List<SiteArticle>();
        SiteMatch? match = null;
        var wikiStatus = site == "miyoushe" ? "skipped" : "unconfigured";
        var forumStatus = site == "bwiki" ? "skipped" : "unconfigured";
        if (site != "miyoushe" && wiki.Length > 0)
        {
            if (!Regex.IsMatch(wiki, @"\A[a-zA-Z0-9_-]+\z")) wikiStatus = "invalid_project";
            else
            {
                try
                {
                    var found = await WikiAsync(wiki, label, site == "auto" ? 1 : page, token).ConfigureAwait(false);
                    if (found.Length == 0 && query.Length > 0 && query != label)
                        found = await WikiAsync(wiki, query, page, token).ConfigureAwait(false);
                    var previous = site == "auto" ? request.Previous : null;
                    if (found.Length > 0)
                        match = RankWiki(found, query, step, previous);
                    articles.AddRange(found);
                    wikiStatus = found.Length == 0 ? "empty" : "ok";
                    if (site == "auto" && game.Length > 0 && found.Length > 0)
                    {
                        var first = found[0];
                        var parsed = await WikiPageAsync(wiki, first.Source.Title, token).ConfigureAwait(false);
                        match = match! with { Series = parsed.Series };
                        articles[0] = new(first.Source, _ => Task.FromResult(parsed.Page));
                    }
                }
                catch (Exception ex) when (Recoverable(ex, token))
                {
                    wikiStatus = articles.Count > 0 ? "partial" : "unavailable";
                }
            }
        }
        token.ThrowIfCancellationRequested();
        if (site != "bwiki" && game.Length > 0)
        {
            if (!Regex.IsMatch(game, @"\A[1-9][0-9]*\z")) forumStatus = "invalid_game";
            else
            {
                // 单篇攻略不一定标系列名。优先查当前匹配的词条，再查系列，二者独立容错。
                var title = match is { Basis: not "searchOrder" } && GuideSearch.IsPublicQuery(new(match.Title))
                    ? match.Title : query;
                var words = new[] { title, match?.Series }.OfType<string>().Where(s => s.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).DefaultIfEmpty(label).ToArray();
                var failures = 0;
                var before = articles.Count;
                foreach (var keyword in words)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var forum = await ForumAsync(game, keyword, label, page, step.Length == 0, token).ConfigureAwait(false);
                        articles.AddRange(forum);
                    }
                    catch (Exception ex) when (Recoverable(ex, token)) { failures++; }
                }
                forumStatus = failures == words.Length ? "unavailable" : failures > 0 ? "partial" :
                    articles.Count > before ? "ok" : "empty";
            }
        }
        token.ThrowIfCancellationRequested();
        var ranked = articles.DistinctBy(a => a.Source.Url)
            .OrderByDescending(a => a.Source.Snippet.Contains(label, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(a => a.Source.Via == "Miyoushe" && a.Source.Snippet.Contains(label, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(a => a.Source.Title.Contains(label, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(a => a.RelatedLine is not null);
        return new((request.Count is int n ? ranked.Take(n) : ranked).ToArray(), wikiStatus, forumStatus, match);
    }

    /// <summary>只重排本次实际命中的词条。助手明确指定的标题优先，同名时参考上次词条及系列。</summary>
    private static SiteMatch RankWiki(SiteArticle[] found, string query, string step, SiteMatch? previous)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var candidates = found.Select(item =>
        {
            var source = item.Source;
            var exactStep = step.Length > 0 &&
                (source.Snippet.Contains(step, comparison) || source.Title.Contains(step, comparison));
            var basis = source.Title.Equals(query, comparison) ? "questTitle" :
                query.Contains(source.Title, comparison) && !query.Equals(step, comparison) ? "titleInQuery" :
                !exactStep ? "searchOrder" :
                source.Title.Equals(previous?.Title, comparison) ? "previousTitle" :
                previous?.Series is { Length: > 0 } series && source.Snippet.Contains(series, comparison)
                    ? "previousSeries" : "stepText";
            return (item, exactStep, basis);
        }).OrderByDescending(c => c.basis == "questTitle")
          .ThenByDescending(c => c.basis == "titleInQuery")
          .ThenByDescending(c => c.basis == "previousTitle")
          .ThenByDescending(c => c.basis == "previousSeries")
          .ThenByDescending(c => c.exactStep).ToArray();
        for (var i = 0; i < candidates.Length; i++) found[i] = candidates[i].item;
        return new(found[0].Source.Title, null, candidates[0].basis, candidates.Count(c => c.exactStep));
    }

    /// <summary>把上游服务错误和失效的文档限定在当前站点，用户取消时立即退出。</summary>
    internal static bool Recoverable(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested && error is HttpRequestException or OperationCanceledException
            or InvalidOperationException or JsonException or KeyNotFoundException or FormatException or RegexMatchTimeoutException;

    /// <summary>只发往固定的公开站点，使用空认证请求并拒绝重定向。</summary>
    private async Task<JsonElement> LoadAsync(string url, CancellationToken token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("LumineDesk/1.0");
        var json = await http.SendAsync(request, null, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<JsonElement>(json);
    }

    /// <summary>MediaWiki 全文搜索返回的页名作为读取凭据。链接和接口均从项目名构造。</summary>
    private async Task<SiteArticle[]> WikiAsync(string project, string keyword, int page, CancellationToken token)
    {
        var baseUrl = $"https://wiki.biligame.com/{project}/";
        var url = baseUrl + "api.php?action=query&format=json&list=search&srnamespace=0&srsearch=" +
            Uri.EscapeDataString(keyword) + "&sroffset=" + (page - 1L) * 10;
        var root = await LoadAsync(url, token).ConfigureAwait(false);
        var hits = root.GetProperty("query").GetProperty("search");
        var results = new List<SiteArticle>();
        foreach (var hit in hits.EnumerateArray())
        {
            if (hit.GetProperty("title").GetString() is not { Length: > 0 } title) continue;
            var raw = hit.TryGetProperty("snippet", out var snippet) ? snippet.GetString() : null;
            var text = string.IsNullOrWhiteSpace(raw) ? "" : PageText.Read(raw, true, 0, null);
            var source = new GuideSource(title, baseUrl + Uri.EscapeDataString(title), text, "BWIKI");
            results.Add(new(source, async ct => (await WikiPageAsync(project, title, ct).ConfigureAwait(false)).Page));
        }
        return results.ToArray();
    }

    /// <summary>读取正文和系列任务的链接标题。目录和推荐链接不作为系列名。</summary>
    private async Task<(GuidePage Page, string? Series)> WikiPageAsync(string project, string title, CancellationToken token)
    {
        var url = $"https://wiki.biligame.com/{project}/api.php?action=parse&format=json&formatversion=2&prop=text&page=" +
            Uri.EscapeDataString(title);
        var root = await LoadAsync(url, token).ConfigureAwait(false);
        var text = root.GetProperty("parse").GetProperty("text");
        var raw = (text.ValueKind == JsonValueKind.Object ? text.GetProperty("*") : text).GetString() ?? "";
        var figures = new List<GuideFigure>();
        var body = PageText.Read(raw, true, 0, null, (address, caption) =>
        {
            if (Figure(address, caption, false) is { } pic) figures.Add(pic);
        });
        string? series = null;
        var heading = raw.IndexOf("id=\"系列任务\"", StringComparison.Ordinal);
        if (heading >= 0)
        {
            var end = raw.IndexOf("<h", heading, StringComparison.OrdinalIgnoreCase);
            var section = raw[heading..(end < 0 ? raw.Length : end)];
            // 关联区按章节、系列排列，最末一级是具体系列名。
            var match = Regex.Match(section, @"<a\b[^>]*\btitle=""([^""]+)""",
                RegexOptions.IgnoreCase | RegexOptions.RightToLeft, TimeSpan.FromSeconds(1));
            var candidate = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            if (GuideSearch.IsPublicQuery(new(candidate))) series = candidate;
        }
        return (new(body, figures.ToArray()), series);
    }

    /// <summary>米游社搜索响应已包含折叠文章的富文本，读图文无需再次请求动态网页。</summary>
    private async Task<SiteArticle[]> ForumAsync(string game, string query, string label, int page, bool matchTerms,
        CancellationToken token)
    {
        var url = $"https://bbs-api.miyoushe.com/post/wapi/searchPosts?gids={game}&keyword=" +
            Uri.EscapeDataString(query) + "&size=20&page=" + page;
        var root = await LoadAsync(url, token).ConfigureAwait(false);
        if (root.GetProperty("retcode").GetInt32() != 0) throw new InvalidOperationException("Forum unavailable");
        var articles = new List<SiteArticle>();
        foreach (var hit in root.GetProperty("data").GetProperty("posts").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var article = ForumArticle.Parse(hit, label, (url, caption) => Figure(url, caption, true), matchTerms);
                if (article is not null) articles.Add(article);
            }
            catch (Exception ex) when (Recoverable(ex, token)) { /* 跳过单条格式不支持的帖子。 */ }
        }
        return articles.ToArray();
    }

    /// <summary>仅接收站点自身图床的标准 HTTPS 图片地址，禁止帖子指定任意网络目的地。</summary>
    private GuideFigure? Figure(string url, string caption, bool forum)
    {
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var link) || link.Scheme != "https" ||
            !link.IsDefaultPort || link.UserInfo.Length != 0 ||
            (forum ? link.IdnHost != "upload-bbs.miyoushe.com" :
                link.IdnHost is not ("i0.hdslb.com" or "i1.hdslb.com" or "i2.hdslb.com"))) return null;
        return new(caption, ct => http.SiteImageAsync(link, ct));
    }
}
