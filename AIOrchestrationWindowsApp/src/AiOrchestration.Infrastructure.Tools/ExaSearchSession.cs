using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiOrchestration.Application.Rag;

namespace AiOrchestration.Infrastructure.Tools;

// A single search owns its session. Only this read-only tool is allowed, never model-selected tools.
internal sealed class ExaSearchSession(HttpClient client)
{
    private const string Endpoint = "https://mcp.exa.ai/mcp?tools=web_search_exa";
    private const string Version = "2025-06-18";
    private const string Tool = "web_search_exa";
    private string? sessionId;

    public async Task<(string Url, string Title)[]> SearchAsync(string query, CancellationToken token)
    {
        try
        {
            var server = await SendAsync(1, "initialize", new
            {
                protocolVersion = Version, capabilities = new { },
                clientInfo = new { name = "AIOrchestration", version = "1.0" }
            }, token);
            if (server.GetProperty("protocolVersion").GetString() != Version ||
                server.GetProperty("serverInfo").GetProperty("name").GetString() != "exa-search-server" ||
                server.GetProperty("capabilities").GetProperty("tools").ValueKind != JsonValueKind.Object)
                throw InvalidResponse();

            await SendAsync(null, "notifications/initialized", new { }, token);
            var snapshot = await SendAsync(2, "tools/list", new { }, token);
            ValidateTool(snapshot);
            var result = await SendAsync(3, "tools/call", new
            {
                name = Tool,
                arguments = new { query, numResults = 3, objective = "Find recent primary sources for the query." }
            }, token);
            if (result.TryGetProperty("isError", out var failed) && failed.GetBoolean())
                throw InvalidResponse();

            return result.GetProperty("content").EnumerateArray()
                .Where(item => item.GetProperty("type").GetString() == "text")
                .SelectMany(item => ParseLinks(item.GetProperty("text").GetString() ?? ""))
                .Take(3).ToArray();
        }
        catch (KeyNotFoundException) { throw InvalidResponse(); }
    }

    private static void ValidateTool(JsonElement snapshot)
    {
        var tools = snapshot.GetProperty("tools");
        if (snapshot.TryGetProperty("nextCursor", out _) || tools.GetArrayLength() != 1 ||
            tools[0].GetProperty("name").GetString() != Tool) throw InvalidResponse();
        var schema = tools[0].GetProperty("inputSchema");
        var inputs = schema.GetProperty("properties");
        if (schema.GetProperty("type").GetString() != "object" || inputs.EnumerateObject().Count() != 3 ||
            inputs.GetProperty("query").GetProperty("type").GetString() != "string" ||
            inputs.GetProperty("objective").GetProperty("type").GetString() != "string" ||
            inputs.GetProperty("numResults").GetProperty("type").GetString() != "number" ||
            !schema.GetProperty("required").EnumerateArray().Select(p => p.GetString())
                .Order(StringComparer.Ordinal).SequenceEqual(["objective", "query"])) throw InvalidResponse();
    }

    private async Task<JsonElement> SendAsync(int? id, string method, object parameters, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (id != 1) request.Headers.Add("MCP-Protocol-Version", Version);
        if (sessionId != null) request.Headers.Add("Mcp-Session-Id", sessionId);
        request.Content = id == null
            ? JsonContent.Create(new { jsonrpc = "2.0", method, @params = parameters })
            : JsonContent.Create(new { jsonrpc = "2.0", id, method, @params = parameters });
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired)
            throw new RagException("WEB_BUSY", "すべての検索先で利用が制限されています。時間をおいて再試行してください。", 503);
        if (id == null && response.StatusCode == HttpStatusCode.Accepted) return default;
        if (id == null || response.StatusCode != HttpStatusCode.OK) throw InvalidResponse();
        if (id == 1 && response.Headers.TryGetValues("Mcp-Session-Id", out var values))
        {
            sessionId = values.Single();
            if (sessionId.Length is 0 or > 512 || sessionId.Any(c => c is < '!' or > '~'))
                throw InvalidResponse();
        }

        await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, token);
        var text = await response.Content.ReadAsStringAsync(token);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            text = ReadEvent(text);
        else if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw InvalidResponse();

        var rpc = JsonSerializer.Deserialize<JsonElement>(text);
        if (rpc.GetProperty("jsonrpc").GetString() != "2.0" || !rpc.GetProperty("id").TryGetInt32(out var actual) ||
            actual != id || rpc.TryGetProperty("error", out _) || rpc.TryGetProperty("method", out _))
            throw InvalidResponse();
        return rpc.GetProperty("result");
    }

    // Accept one response event only. Never act on server requests or tool-list changes.
    private static string ReadEvent(string stream)
    {
        using var reader = new StringReader(stream);
        string? data = null;
        while (reader.ReadLine() is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            if (data != null) throw InvalidResponse();
            data = line[5..].TrimStart();
        }
        return data ?? throw InvalidResponse();
    }

    private static IEnumerable<(string Url, string Title)> ParseLinks(string text)
    {
        using var reader = new StringReader(text);
        string? previous = null;
        while (reader.ReadLine() is { } line)
        {
            if (previous?.StartsWith("Title: ", StringComparison.Ordinal) == true &&
                line.StartsWith("URL: https://", StringComparison.OrdinalIgnoreCase))
                yield return (line[5..].Trim(), previous[7..].Trim());
            previous = line;
        }
    }

    private static RagException InvalidResponse() => new("WEB_UNAVAILABLE",
        "Exa で検索できませんでした。時間をおくか、Web検索をオフにしてください。", 503);
}
