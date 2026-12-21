using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Infrastructure.Models;

public sealed partial class HubCatalog(HubTransport hub, Func<long> availableMemory) : IModelCatalogPort
{
    private static readonly CatalogEntryV1[] Picks =
    [
        new("Qwen/Qwen2.5-0.5B-Instruct-GGUF", 0, 0, null, "小容量の多言語チャット候補"),
        new(LocalRagEmbedding.QwenRepository, 0, 0, null, "日本語対応・ナレッジ検索専用の埋め込みモデル"),
        new("TheBloke/TinyLlama-1.1B-Chat-v1.0-GGUF", 0, 0, null, "量子化方式を比較できる軽量モデル"),
        new("Qwen/Qwen2.5-Coder-1.5B-Instruct-GGUF", 0, 0, null, "コード作成向けの小型モデル")
    ];

    internal static bool Hex(string? value, int length) =>
        value?.Length == length && value.All(char.IsAsciiHexDigit);

    internal static string? String(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() : null;

    [GeneratedRegex(@"^[a-zA-Z0-9_][\w.-]{0,95}/[a-zA-Z0-9_][\w.-]{0,95}$", RegexOptions.ECMAScript)]
    private static partial Regex RepositoryPattern();
    internal static bool ValidRepo(string repo) => RepositoryPattern().IsMatch(repo) &&
        !repo.Contains("..", StringComparison.Ordinal) && !repo.EndsWith('.');
    private static void RequireRepo(string repo)
    {
        if (!ValidRepo(repo)) throw new ArgumentException("リポジトリIDの形式が無効です。");
    }

    public async Task<CatalogPageV1> SearchAsync(CatalogQueryV1 query, CancellationToken token)
    {
        var q = query.Q.Trim();
        if (q.Length > 1024 || q.Any(char.IsControl) || query.Cursor?.Length > 2048)
            throw new ArgumentException("検索条件が長すぎるか無効です。");
        var sort = query.Sort switch
        {
            "match" => null, "likes" => "likes", "downloads" => "downloads", "updated" => "lastModified",
            _ => throw new ArgumentException("並び順が無効です。")
        };
        if (ParseSource(q) is { } source)
        {
            try
            {
                var item = await ReadDetailAsync(source.Repository, source.Revision, false, token);
                var variants = source.File == null ? item.Variants
                    : item.Variants.Where(v => v.Files.Any(f => f.Path == source.File)).ToArray();
                if ((source.File != null || query.Gguf) && variants.Count == 0 ||
                    query.Fits && !variants.Any(v => v.Fit == "fits")) return new([], null);
                return new([new(item.RepositoryId, item.Downloads, item.Likes, item.Updated, Commit: item.Commit, FilePath: source.File)], null);
            }
            catch (CatalogException ex) when (ex.Status == 404) { return new([], null); }
        }
        List<CatalogEntryV1> entries;
        string? cursor = null;
        if (q.Length == 0)
        {
            entries = [.. Picks];
            // Picks are editorial. For alternate ordering use current Hub statistics.
            if (sort != null)
            {
                entries = (await Task.WhenAll(entries.Select(async item =>
                {
                    using var response = await hub.OpenAsync("api/models/" + item.RepositoryId, false, token);
                    using var doc = await HubTransport.JsonAsync(response, token);
                    return ParseEntry(doc.RootElement) with { Reason = item.Reason };
                }))).ToList();
                entries = (sort == "lastModified" ? entries.OrderByDescending(x => x.Updated)
                    : entries.OrderByDescending(x => sort == "likes" ? x.Likes : x.Downloads)).ToList();
            }
        }
        else
        {
            var path = "api/models?limit=20&expand=likes&expand=downloads&expand=lastModified&search=" + Uri.EscapeDataString(q);
            if (sort != null) path += "&sort=" + sort + "&direction=-1";
            if (query.Gguf) path += "&filter=gguf";
            if (query.Cursor != null) path += "&cursor=" + Uri.EscapeDataString(query.Cursor);
            using var response = await hub.OpenAsync(path, false, token);
            using var doc = await HubTransport.JsonAsync(response, token);
            entries = doc.RootElement.EnumerateArray().Select(ParseEntry).Where(x => ValidRepo(x.RepositoryId)).ToList();
            if (response.Headers.TryGetValues("Link", out var links))
                cursor = NextCursor(string.Join(",", links));
        }

        if (query.Fits)
        {
            using var throttle = new SemaphoreSlim(4);
            var matches = await Task.WhenAll(entries.Select(async item =>
            {
                await throttle.WaitAsync(token);
                try
                {
                    var detail = await GetAsync(item.RepositoryId, null, false, token);
                    return detail.Variants.Any(v => v.Fit == "fits") ? item : null;
                }
                catch (CatalogException ex) when (ex.Status is 403 or 404) { return null; }
                finally { throttle.Release(); }
            }));
            entries = matches.OfType<CatalogEntryV1>().ToList();
        }
        return new(entries, cursor);
    }

    private static string? NextCursor(string link)
    {
        foreach (var segment in link.Split(','))
        {
            var end = segment.IndexOf('>');
            var start = segment.IndexOf('<');
            if (start < 0 || end <= start || !segment[(end + 1)..].Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Uri.TryCreate(segment[(start + 1)..end], UriKind.Absolute, out var uri) || uri.Host != "huggingface.co") continue;
            foreach (var pair in uri.Query.TrimStart('?').Split('&'))
                if (pair.StartsWith("cursor=", StringComparison.Ordinal) && pair.Length is > 7 and <= 2055)
                    return Uri.UnescapeDataString(pair[7..]);
        }
        return null;
    }

    private sealed record Source(string Repository, string? Revision, string? File);

    private static Source? ParseSource(string input)
    {
        if (ValidRepo(input)) return new(input, null, null);
        if (!input.Contains("://", StringComparison.Ordinal)) return null;
        const string prefix = "https://huggingface.co/";
        if (!input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || input.Contains('?') || input.Contains('#'))
            throw new ArgumentException("Hugging Face のリポジトリURLを指定してください。");
        var parts = input[prefix.Length..].TrimEnd('/').Split('/');
        if (parts.Length < 2) throw new ArgumentException("リポジトリIDが必要です。");
        var repo = parts[0] + "/" + parts[1];
        RequireRepo(repo);
        if (parts.Length == 2) return new(repo, null, null);
        if (!(parts.Length == 4 && parts[2] == "tree" || parts.Length >= 5 && parts[2] == "resolve"))
            throw new ArgumentException("tree または resolve のモデルURLを指定してください。");
        var revision = Uri.UnescapeDataString(parts[3]);
        if (revision.Length > 128 || revision.Split('/').Any(s => s.Length == 0 || s is "." or ".." ||
            !s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-')))
            throw new ArgumentException("Revision が無効です。");
        if (parts.Length == 4) return new(repo, revision, null);
        var path = string.Join("/", parts.Skip(4).Select(Uri.UnescapeDataString));
        if (!GgufVariants.SafePath(path)) throw new ArgumentException("配布ファイルのパスが無効です。");
        return new(repo, revision, path);
    }

    private static CatalogEntryV1 ParseEntry(JsonElement e) => new(String(e, "id") ?? "",
        e.TryGetProperty("downloads", out var d) && d.TryGetInt64(out var downloads) ? downloads : 0,
        e.TryGetProperty("likes", out var l) && l.TryGetInt64(out var likes) ? likes : 0,
        DateTimeOffset.TryParse(String(e, "lastModified"), out var updated) ? updated : null);

    public Task<CatalogDetailV1> GetAsync(string repository, string? commit, bool includeReadme, CancellationToken token)
    {
        RequireRepo(repository);
        if (commit != null && !Hex(commit, 40)) throw new ArgumentException("commit ID が無効です。");
        return ReadDetailAsync(repository, commit, includeReadme, token);
    }

    private async Task<CatalogDetailV1> ReadDetailAsync(string repository, string? revision, bool includeReadme, CancellationToken token)
    {
        var path = "api/models/" + repository + (revision == null ? "" : "/revision/" + Uri.EscapeDataString(revision)) + "?blobs=true";
        using var response = await hub.OpenAsync(path, false, token);
        using var doc = await HubTransport.JsonAsync(response, token);
        var model = doc.RootElement;
        var sha = String(model, "sha");
        if (!Hex(sha, 40) || Hex(revision, 40) && !string.Equals(sha, revision, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(String(model, "id"), repository, StringComparison.OrdinalIgnoreCase))
            throw HubTransport.InvalidData("リポジトリまたはリビジョンが一致しません。");
        var license = model.TryGetProperty("cardData", out var card) ? String(card, "license") : null;
        var restricted = model.TryGetProperty("gated", out var gated) && gated.ValueKind is not (JsonValueKind.False or JsonValueKind.Null)
            || model.TryGetProperty("private", out var privacy) && privacy.ValueKind == JsonValueKind.True;
        var variants = model.TryGetProperty("siblings", out var siblings) && siblings.ValueKind == JsonValueKind.Array
            ? GgufVariants.Parse(siblings, availableMemory()) : [];
        var readme = "";
        if (includeReadme)
        {
            try
            {
                using var file = await hub.OpenAsync(repository + "/raw/" + sha + "/README.md", false, token);
                readme = Encoding.UTF8.GetString(await HubTransport.ReadBoundedAsync(file.Content, 512 * 1024, token));
            }
            catch (CatalogException ex) { readme = "README を表示できません (" + ex.Code + ")。"; }
        }
        var tags = model.TryGetProperty("tags", out var rawTags) && rawTags.ValueKind == JsonValueKind.Array
            ? rawTags.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String)
                .Select(t => t.GetString()!).Where(t => t is "gguf" or "text-generation" or "image-text-to-text" or "vision" or "tool-use" or "reasoning").Distinct().ToArray()
            : [];
        var summary = ParseEntry(model);
        return new(summary.RepositoryId, sha!, string.IsNullOrWhiteSpace(license) ? "unknown" : license.Trim(),
            restricted, readme, variants, tags, summary.Downloads, summary.Likes, summary.Updated);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, Extended;
    }
    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    public static long AvailablePhysicalMemory()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return OperatingSystem.IsWindows() && GlobalMemoryStatusEx(ref status) ? (long)status.AvailablePhysical : 0;
    }
}
