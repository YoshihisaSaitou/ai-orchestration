using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Infrastructure.Rag;

public sealed partial class RagService(IRagStorage storage, IRagEmbedding embedding,
    Func<byte[], IPdfOcr>? createOcr = null, IRagVision? vision = null) : IRagSearch
{
    private readonly ConcurrentDictionary<string, RagJobV1> _jobs = new();
    private readonly SemaphoreSlim _imports = new(1, 1);

    public RagJobV1 Job(string id) => _jobs.TryGetValue(id, out var job) ? job :
        throw new RagException("RAG_JOB_MISSING", "処理履歴がありません。一覧を確認してください。", 404);

    public async Task<string> ScopeAsync(string project, string chat, CancellationToken token)
    {
        if (await storage.ScopeAsync(chat, token) != project) throw RagException.Scope();
        return project;
    }

    public async Task<RagLibraryV1> ListAsync(string project, string chat, CancellationToken token)
    {
        var (sources, degraded) = await storage.ListAsync(await ScopeAsync(project, chat, token), token);
        return new(sources, embedding.Models(), degraded) { VisionModels = vision?.Models() ?? [] };
    }

    public async Task<RagSourceV1> ImportAsync(string project, RagImportV1 input, string? id, long version, CancellationToken token)
    {
        await ScopeAsync(project, input.ChatId, token);
        if (!RagFiles.Allowed(input.Name) || !Guid.TryParseExact(input.JobId, "N", out _) ||
            (RagFiles.IsDocument(input.Name)
                ? input.Text != "" || input.Document is not { Length: > 0 and <= RagFiles.MaxDocumentBytes }
                : input.Document != null || string.IsNullOrWhiteSpace(input.Text) || input.Text.Contains('\0') ||
                  Encoding.UTF8.GetByteCount(input.Text) > RagFiles.MaxBytes))
            throw new RagException("RAG_FILE", "ファイル名、文字コード、サイズを確認してください。");
        if (!embedding.Models().Any(m => m.Id == input.ProfileId)) throw RagException.Model();
        if (input.VisionModelId != null && (!RagFiles.IsDocument(input.Name) ||
            vision?.Models().Any(m => m.Id == input.VisionModelId) != true)) throw RagException.VisionModel();
        await _imports.WaitAsync(token);
        try
        {
            var (sources, degraded) = await storage.ListAsync(project, token);
            if (degraded) throw RagException.Index();
            var existing = sources.FirstOrDefault(s => string.Equals(s.Name, input.Name, StringComparison.OrdinalIgnoreCase));
            if (existing?.Id != id || (existing?.Version ?? 0) != version) throw RagException.Conflict();
            if (_jobs.Count >= 512) _jobs.TryRemove(_jobs.Keys.First(), out _);
            var job = new RagJobV1(input.JobId, "extract", 0, 0);
            if (!_jobs.TryAdd(input.JobId, job)) throw RagException.Conflict();
            try
            {
                if (existing != null && existing.Hash == RagDigest.SourceHash(input) && existing.ProfileId == input.ProfileId &&
                    existing.VisionModelId == input.VisionModelId)
                {
                    _jobs[input.JobId] = job with { State = "completed", Total = existing.Chunks, Completed = existing.Chunks };
                    return existing;
                }
                var chunks = input.Document == null ? Split(input.Text)
                    : await DocumentExtractor.ExtractAsync(input.Name, input.Document, createOcr,
                        (completed, total) => _jobs[input.JobId] = job = new(input.JobId, "ocr", completed, total), token,
                        input.VisionModelId, input.VisionModelId == null ? null : (jpeg, completed, total) =>
                        {
                            _jobs[input.JobId] = job = new(input.JobId, "vision", completed, total);
                            return vision!.DescribeAsync(input.VisionModelId, jpeg, token);
                        });
                var parts = chunks.Take(10001).ToArray();
                if (parts.Length > 10000) throw new RagException("rag_index_required", "資料を分割してください。");
                if (parts.Length == 0) throw RagException.InvalidData();
                var pieces = new RagPiece[parts.Length];
                for (int i = 0; i < parts.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    _jobs[input.JobId] = job = new(input.JobId, "embed", i, parts.Length);
                    var (text, locator) = parts[i];
                    pieces[i] = new(text, locator, string.Join(' ', Terms(text)),
                        Normalize(await embedding.EmbedAsync(input.ProfileId, text, token)));
                }
                _jobs[input.JobId] = job = job with { State = "index", Completed = parts.Length };
                var result = await storage.SaveAsync(project, input, id, version, pieces, token);
                _jobs[input.JobId] = job with { State = "completed" };
                return result;
            }
            catch
            {
                _jobs[input.JobId] = job with { State = token.IsCancellationRequested ? "cancelled" : "failed" };
                throw;
            }
        }
        finally { _imports.Release(); }
    }

    public static IEnumerable<(string Text, string Locator)> Split(string content)
    {
        var text = content.ReplaceLineEndings("\n");
        int start = 0, line = 1;
        string heading = "";
        while (start < text.Length)
        {
            int end = Math.Min(start + 512, text.Length);
            if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
            int boundary = text.IndexOf("\n#", start, end - start, StringComparison.Ordinal);
            if (boundary >= start) end = boundary + 1;
            else if (end < text.Length)
            {
                var last = text.LastIndexOf('\n', end - 1, end - start);
                if (last > start + 128) end = last + 1;
            }
            var chunk = text[start..end];
            if (chunk.StartsWith('#'))
            {
                var title = chunk.Split('\n', 2)[0].Trim();
                heading = " " + string.Concat(title.EnumerateRunes().Take(70));
            }
            var breaks = chunk.Count(c => c == '\n');
            if (!string.IsNullOrWhiteSpace(chunk))
                yield return (chunk.TrimEnd(), $"L{line}–{line + breaks - (chunk.EndsWith('\n') ? 1 : 0)}{heading}");
            if (end == text.Length) yield break;
            var next = chunk.EndsWith('\n') ? end : end - 64;
            if (char.IsLowSurrogate(text[next])) next++;
            line += text[start..next].Count(c => c == '\n');
            start = next;
        }
    }

    [GeneratedRegex(@"[a-zA-Z0-9_]+|[\p{L}\p{M}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    private static IEnumerable<string> Terms(string text)
    {
        foreach (Match word in Words().Matches(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant()))
        {
            var s = word.Value;
            if (s.Length < 2 || char.IsAscii(s[0])) yield return s;
            else for (int i = 1; i < s.Length; ++i) yield return s[(i - 1)..(i + 1)];
        }
    }

    private static float[] Normalize(float[] v)
    {
        var norm = Math.Sqrt(v.Sum(x => (double)x * x));
        if (v.Length is < 1 or > 8192 || !double.IsFinite(norm) || norm <= 0) throw RagException.InvalidData();
        return v.Select(x => (float)(x / norm)).ToArray();
    }

    public Task<RagHitV1[]> SearchAsync(string project, RagQueryV1 query, CancellationToken token) =>
        SearchCoreAsync(project, query, false, token);

    private async Task<RagHitV1[]> SearchCoreAsync(string project, RagQueryV1 query, bool strict, CancellationToken token)
    {
        await ScopeAsync(project, query.ChatId, token);
        if (string.IsNullOrWhiteSpace(query.Query) || query.Query.Length > 32768 || query.TopK is < 1 or > 20 ||
            query.SourceIds is not { Length: >= 1 and <= 256 } || query.SourceIds.Any(string.IsNullOrWhiteSpace) ||
            string.IsNullOrWhiteSpace(query.ProfileId)) throw RagException.Scope();
        var match = string.Join(" OR ", Terms(query.Query).Distinct().Take(64).Select(t => $"\"{t}\""));
        var (sources, degraded) = await storage.ListAsync(project, token);
        if (degraded) throw RagException.Index();
        if (sources.Count(s => s.ProfileId == query.ProfileId && query.SourceIds.Contains(s.Id)) != query.SourceIds.Length)
            throw RagException.Scope();
        var shortQuery = string.Concat(query.Query.EnumerateRunes().Take(512));
        var q = Normalize(await embedding.EmbedAsync(query.ProfileId, shortQuery, token));
        // Re-read the authorised version after the potentially long model call.
        var items = await storage.FindAsync(project, query, match, DateTimeOffset.UtcNow, token, strict);
        double Cosine(RagCandidate item)
        {
            if (item.Vector.Length != q.Length) throw RagException.InvalidData();
            double sum = 0;
            for (int i = 0; i < q.Length; i++) sum += q[i] * (double)item.Vector[i];
            return double.IsFinite(sum) ? sum : throw RagException.InvalidData();
        }
        var vector = items.OrderByDescending(Cosine).ThenBy(x => x.Hit.ChunkId, StringComparer.Ordinal)
            .Take(20).Select((item, i) => (item, score: 1d / (61 + i))).ToDictionary(x => x.item, x => x.score);
        return items.Where(x => x.KeywordRank != null || vector.ContainsKey(x))
            .Select(x => x.Hit with { Score = vector.GetValueOrDefault(x) + (x.KeywordRank is int r ? 1d / (60 + r) : 0) })
            .OrderByDescending(x => x.Score).ThenBy(x => x.ChunkId, StringComparer.Ordinal).Take(query.TopK).ToArray();
    }

    public async Task<RagSnapshot> SnapshotAsync(string project, string chat, string query, RagSelectionV1 selection, CancellationToken token)
    {
        if (selection.Mode is not ("AUTO" or "STRICT")) throw RagException.Scope();
        var hits = await SearchCoreAsync(project, new(chat, query, selection.SourceIds, selection.ProfileId), selection.Mode == "STRICT", token);
        return new(selection.Mode, selection.ProfileId, selection.SourceIds, hits.Select(h => h.ChunkId).ToArray(),
            hits.FirstOrDefault()?.RetrievedAt ?? DateTimeOffset.UtcNow);
    }
}
