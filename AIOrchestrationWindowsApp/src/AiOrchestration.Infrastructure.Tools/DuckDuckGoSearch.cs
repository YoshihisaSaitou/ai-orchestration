using System.Diagnostics;
using System.Net;
using System.Globalization;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Infrastructure.Tools;

public sealed class DuckDuckGoSearch(HttpClient client, IClock clock) : IWebSearch, IDisposable
{
    private static readonly Uri Endpoint = new("https://html.duckduckgo.com/html/");
    private const int MaxBytes = 2 * 1024 * 1024;

    public static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = async (context, token) =>
        {
            var target = context.DnsEndPoint;
            if (!IsPublicName(target.Host) || target.Port != Endpoint.Port) throw new IOException();
            var addresses = await Dns.GetHostAddressesAsync(target.Host, token);
            // Connect to the checked addresses themselves, without resolving the name a second time.
            var allowed = addresses.Where(IsPublic).ToArray();
            if (allowed.Length == 0) throw new IOException();
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(allowed, target.Port, token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    });

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        return bytes.Length == 16
            ? bytes[0] is >= 0x20 and <= 0x3f && bytes is not [0x20, 0x02, ..] and not [0x20, 0x01, 0x0d, 0xb8, ..]
            : bytes is not [0 or 10 or 127 or >= 224, ..] and not [100, >= 64 and <= 127, ..]
                and not [168, 63, 129, 16] and not [169, 254, ..] and not [172, >= 16 and <= 31, ..] and not [192, 168, ..]
                and not [192, 0, 0 or 2, ..] and not [198, 18 or 19, ..] and not [198, 51, 100, ..]
                and not [203, 0, 113, ..];
    }

    public async Task<WebEvidenceV1> SearchAsync(string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var (provider, links) = await FindAsync(query, deadline.Token);
            var sources = await Task.WhenAll(links.Select(link =>
                ReadSourceAsync(link.Url!, link.Title, link.Snippet, deadline.Token)));
            deadline.Token.ThrowIfCancellationRequested();
            var pages = sources.OfType<WebSourceV1>().ToArray();
            if (pages.Length == 0)
                throw new RagException("WEB_EMPTY", "参照できるページ本文がありません。検索する質問を変えてください。");
            return new(provider, RagDigest.Hash(query), clock.UtcNow, timer.ElapsedMilliseconds, pages);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new RagException("WEB_TIMEOUT", "Web検索がタイムアウトしました。時間をおいて再試行してください。", 503);
        }
        catch (Exception ex) when (ex is JsonException || IsDownloadError(ex))
        {
            throw Unavailable();
        }
    }

    private sealed record Hit(Uri? Url, string Title, string? Snippet);
    private sealed record SearchResponse(bool Success, SearchData? Data);
    private sealed record SearchData(SearchItem?[]? Web);
    private sealed record SearchItem(string? Url, string? Title, string? Description);

    private async Task<(string Provider, Hit[] Hits)> FindAsync(string query, CancellationToken token)
    {
        var target = new Uri(Endpoint, "?kl=jp-jp&q=" + Uri.EscapeDataString(query));
        try
        {
            using var results = await DownloadAsync(target, token);
            var hits = ValidHits(results.QuerySelectorAll("a.result__a")
                .Select(a => new Hit(Destination(a.GetAttribute("href")), a.TextContent,
                    a.Closest(".result")?.QuerySelector(".result__snippet")?.TextContent)));
            return ("web.duckduckgo.v1", hits);
        }
        catch (RagException error) when (error.Code == "WEB_BUSY")
        {
            // Only a restriction on the search itself authorizes a second destination.
            token.ThrowIfCancellationRequested();
            return await SearchAlternativesAsync(query, token);
        }
    }

    private async Task<(string Provider, Hit[] Hits)> SearchAlternativesAsync(string query, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.firecrawl.dev/v2/search")
        {
            Content = JsonContent.Create(new { query, country = "JP", limit = 3 })
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.PaymentRequired)
        {
            response.Dispose();
            var links = await new ExaSearchSession(client).SearchAsync(query, token);
            return ("web.exa.fallback.v1", ValidHits(links.Select(link => new Hit(Destination(link.Url), link.Title, null))));
        }
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new RagException("WEB_BUSY", "DuckDuckGo と Firecrawl の両方で検索が制限されています。時間をおいて再試行してください。", 503);
        if (response.StatusCode != HttpStatusCode.OK ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw Unavailable();

        await response.Content.LoadIntoBufferAsync(MaxBytes, token);
        var body = await response.Content.ReadFromJsonAsync<SearchResponse>(token);
        if (body is not { Success: true, Data.Web: { Length: <= 3 } items }) throw Unavailable();
        return ("web.firecrawl.fallback.v1", ValidHits(items.OfType<SearchItem>()
            .Select(item => new Hit(Destination(item.Url), item.Title ?? "", item.Description))));
    }

    private static Hit[] ValidHits(IEnumerable<Hit> hits) =>
        hits.Where(hit => hit.Url != null).DistinctBy(hit => hit.Url).Take(3).ToArray();

    private static bool IsDownloadError(Exception ex) =>
        ex is HttpRequestException or IOException or InvalidOperationException or ArgumentException;

    private static RagException Unavailable() => new("WEB_UNAVAILABLE",
        "Web検索の結果を取得できません。接続を確認するか、Web検索をオフにしてください。", 503);

    private static RagException Busy() => new("WEB_BUSY",
        "検索先が一時的にアクセスを制限しているか、本人確認を求めています。時間をおいて再試行してください。", 503);

    private async Task<IHtmlDocument> DownloadAsync(Uri uri, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("AIOrchestration/1.0 (Windows desktop; interactive search)");
        request.Headers.Accept.ParseAdd("text/html");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Accepted or HttpStatusCode.Forbidden)
            throw Busy();
        if (response.StatusCode != HttpStatusCode.OK ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
            throw Unavailable();

        await response.Content.LoadIntoBufferAsync(MaxBytes, token);
        var html = await response.Content.ReadAsStringAsync(token);
        // A standalone parser does not navigate, run scripts or load subresources.
        var page = await new HtmlParser().ParseDocumentAsync(html, token);
        if (page.QuerySelector("#challenge-form, #anomaly-modal, #cf-challenge-running, form[action*='anomaly.js']") == null)
            return page;
        page.Dispose();
        throw Busy();
    }

    private static bool IsPublicName(string host)
    {
        host = host.TrimEnd('.');
        return Uri.CheckHostName(host) == UriHostNameType.Dns && host.Contains('.') &&
            !new[] { ".local", ".localhost", ".internal", ".home.arpa", ".onion" }
                .Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    private static Uri? Destination(string? href)
    {
        if (href is not { Length: > 0 and <= 4096 } || !Uri.TryCreate(Endpoint, href, out var uri)) return null;
        if (uri.Host == "duckduckgo.com" && uri.AbsolutePath == "/l/")
        {
            var url = System.Web.HttpUtility.ParseQueryString(uri.Query)["uddg"];
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return null;
        }
        if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.IsLoopback || !IsPublicName(uri.Host) || uri.Host is "duckduckgo.com" or "api.firecrawl.dev" or "mcp.exa.ai" ||
            uri.Host.EndsWith(".duckduckgo.com", StringComparison.OrdinalIgnoreCase) ||
            uri.AbsoluteUri.Length > 1024) return null;
        return new Uri(uri.GetLeftPart(UriPartial.Query));
    }

    private async Task<WebSourceV1?> ReadSourceAsync(Uri url, string heading, string? snippet, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var page = await DownloadAsync(url, timeout.Token);
            var published = page.QuerySelector("meta[property='article:published_time']")?.GetAttribute("content");
            foreach (var node in page.QuerySelectorAll("script, style, template, nav, footer, aside, form, noscript, iframe, svg, [hidden]"))
                node.Remove();
            var content = page.QuerySelector("article") ?? page.QuerySelector("main") ?? page.Body;
            if (content == null) return null;
            var text = string.Join(" ", content.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length == 0) return null;

            // The search snippet is a locator only. Never use it in place of page text.
            var anchor = snippet?.Split(["...", "…", "。", "\n"], StringSplitOptions.TrimEntries)
                .FirstOrDefault(s => s.Length >= 12);
            int index = anchor == null ? 0 : text.IndexOf(anchor[..Math.Min(anchor.Length, 48)], StringComparison.OrdinalIgnoreCase);
            var start = Math.Max(0, index - 180);
            if (char.IsLowSurrogate(text[start])) start++;
            var excerpt = Clip(text[start..].Trim(), 800);
            if (string.IsNullOrWhiteSpace(excerpt)) return null;
            var title = string.IsNullOrWhiteSpace(page.Title) ? heading : page.Title;
            var date = DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var value) ? value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
            return new(Clip(string.IsNullOrWhiteSpace(title) ? url.Host : title, 120),
                url.AbsoluteUri, excerpt, RagDigest.Hash(excerpt), date);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is RagException || IsDownloadError(ex)) { return null; }
    }

    private static string Clip(string text, int limit)
    {
        if (text.Length > limit) text = text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];
        return new string(text.Select(c => char.IsControl(c) || c is >= '\u202a' and <= '\u202e' ? ' ' : c).ToArray());
    }

    public void Dispose() => client.Dispose();
}
