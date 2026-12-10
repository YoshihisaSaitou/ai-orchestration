using System.Net;
using System.Text;
using System.Text.Json;
using AiOrchestration.Application.Ports;

namespace AiOrchestration.Infrastructure.Models;

public sealed class HubTransport(HttpClient client) : IDisposable
{
    public void Dispose() => client.Dispose();
    public static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<HttpResponseMessage> OpenAsync(string path, bool weights, CancellationToken token, long offset = 0)
    {
        var uri = new Uri("https://huggingface.co/" + path);
        for (int hop = 0; hop <= 5; hop++)
        {
            var cdn = uri.Host is "cas-bridge.xethub.hf.co" or "cdn-lfs.huggingface.co" or
                "us.aws.cdn.hf.co" or "us.gcp.cdn.hf.co" or
                "transfer.xethub.hf.co" or "transfer.xethub-eu.hf.co" or
                "cas-server.xethub.hf.co" or "cas-server.xethub-eu.hf.co" or
                "cdn-lfs.hf.co" or "cdn-lfs-us-1.hf.co" or "cdn-lfs-eu-1.hf.co";
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                !(uri.Host == "huggingface.co" || weights && cdn))
                throw InvalidData("配布元の転送先を確認できません。");

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (offset > 0) request.Headers.Range = new(offset, null);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next)
            {
                response.Dispose();
                uri = new Uri(uri, next);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.OK || offset > 0 && response.StatusCode == HttpStatusCode.PartialContent)
                return response;

            var status = (int)response.StatusCode;
            response.Dispose();
            throw status switch
            {
                401 or 403 => new CatalogException("HUB_ACCESS_DENIED", "このリポジトリにはアクセス権が必要です。", 403),
                404 => new CatalogException("HUB_NOT_FOUND", "対象は Hugging Face に見つかりませんでした。", 404),
                429 => new CatalogException("HUB_RATE_LIMIT", "Hugging Face の利用上限に達しました。時間をおいて再試行してください。", 429, true),
                _ => new CatalogException("HUB_UNAVAILABLE", "Hugging Face から取得できませんでした。", 502, status >= 500)
            };
        }
        throw InvalidData("配布元の転送回数が上限を超えました。");
    }

    public static async Task<JsonDocument> JsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw InvalidData("カタログの形式を確認できません。");
        try
        {
            var data = await ReadBoundedAsync(response.Content, 8 * 1024 * 1024, token);
            return JsonDocument.Parse(data);
        }
        catch (JsonException) { throw InvalidData("カタログの内容を読み取れません。"); }
    }

    public static async Task<byte[]> ReadBoundedAsync(HttpContent content, int max, CancellationToken token)
    {
        if (content.Headers.ContentLength > max)
            throw InvalidData("メタデータがサイズ上限を超えています。");
        await using var stream = await content.ReadAsStreamAsync(token);
        using var result = new MemoryStream();
        byte[] buffer = new byte[16384];
        int n;
        while ((n = await stream.ReadAsync(buffer, token)) > 0)
        {
            if (result.Length + n > max) throw InvalidData("メタデータがサイズ上限を超えています。");
            result.Write(buffer, 0, n);
        }
        return result.ToArray();
    }

    internal static CatalogException InvalidData(string message) => new("HUB_METADATA_INVALID", message, 502);
}
