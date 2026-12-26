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

    public async Task<RagSourceV1> ImportAsync(string project, RagImportV1 input, string? id, long version, CancellationToken token,
        int capacity = RagFiles.Large)
    {
        await ScopeAsync(project, input.ChatId, token);
        if (capacity is < 0 or > RagFiles.Large || !RagFiles.Allowed(input.Name) || !Guid.TryParseExact(input.JobId, "N", out _) ||
            (RagFiles.IsDocument(input.Name)
                ? input.Text != "" || input.Document is not { Length: > 0 } || input.Document.Length > RagFiles.FileLimit(input.Name, capacity)
                : input.Document != null || string.IsNullOrWhiteSpace(input.Text) || input.Text.Contains('\0') ||
                  Encoding.UTF8.GetByteCount(input.Text) > RagFiles.TextLimit(capacity)))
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
                var hash = RagDigest.SourceHash(input);
                if (existing != null && existing.Hash == hash && existing.ProfileId == input.ProfileId &&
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
                        }, RagFiles.TextLimit(capacity));
                var parts = chunks.Take(RagFiles.MaxChunks + 1).ToArray();
                if (parts.Length > RagFiles.MaxChunks) throw new RagException("rag_index_required", "資料を分割してください。");
                if (parts.Length == 0) throw RagException.InvalidData();
                var known = await storage.PrepareVectorsAsync(project, input, id, token);
                var batch = new List<RagVector>(16);
                var pieces = new RagPiece[parts.Length];
                for (int i = 0; i < parts.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    _jobs[input.JobId] = job = new(input.JobId, "embed", i, parts.Length);
                    var (text, locator) = parts[i];
                    var key = RagDigest.Hash(text);
                    pieces[i] = new(text, locator, string.Join(' ', Terms(text)), key);
                    if (!known.Add(key)) continue;
                    batch.Add(new(key, Normalize(await embedding.EmbedAsync(input.ProfileId, text, token))));
                    var memory = GC.GetGCMemoryInfo();
                    var pressure = memory.HighMemoryLoadThresholdBytes > 0 &&
                        memory.MemoryLoadBytes > memory.HighMemoryLoadThresholdBytes * .9;
                    if (i == 0 || batch.Count >= (pressure ? 4 : 16))
                    {
                        await storage.StageVectorsAsync(project, input, batch, token);
                        batch.Clear();
                    }
                }
                if (batch.Count > 0) await storage.StageVectorsAsync(project, input, batch, token);
                _jobs[input.JobId] = job = job with { State = "index", Completed = parts.Length };
                var result = await storage.SaveAsync(project, input, id, version, hash, pieces, token);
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
            var (end, forced) = ChunkEnd(text, start);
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
            var next = forced ? end - 64 : end;
            if (char.IsLowSurrogate(text[next])) next++;
            line += text[start..next].Count(c => c == '\n');
            start = next;
        }
    }

    private static (int End, bool Forced) ChunkEnd(string text, int start)
    {
        int limit = Math.Min(start + 512, text.Length);
        if (limit < text.Length && char.IsLowSurrogate(text[limit])) limit--;
        int heading = text.IndexOf("\n#", start, limit - start, StringComparison.Ordinal);
        if (heading >= 0) return (heading + 1, false);
        if (limit == text.Length) return (limit, false);

        // A natural break needs no overlap. Duplicating a sentence can make an exact quote ambiguous.
        int paragraph = 0, sentence = 0, line = 0;
        for (int i = start; i < limit; i++)
        {
            if (text[i] == '\n')
            {
                line = i + 1;
                if (i > start && text[i - 1] == '\n') paragraph = line;
            }
            else if (text[i] is '。' or '！' or '？' or '!' or '?')
            {
                int end = i + 1;
                const string closing = "」』）】”)";
                while (end < limit && closing.Contains(text[end])) end++;
                if (end == limit && closing.Contains(text[end])) continue;
                if (end < limit && text[end] == '\n') end++;
                sentence = end;
            }
        }
        if (paragraph > start + 128) return (paragraph, false);
        if (sentence > start + 128) return (sentence, false);
        if (line > start + 128) return (line, false);
        if (sentence > start) return (sentence, false);
        return (limit, true);
    }

    [GeneratedRegex(@"[a-zA-Z0-9_]+|[\p{L}\p{M}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    internal static string NormalizeText(string text) => text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();

    internal static IEnumerable<string> Terms(string text)
    {
        foreach (Match word in Words().Matches(NormalizeText(text)))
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
            query.SourceIds is not { Length: >= 1 and <= RagFiles.MaxFiles } || query.SourceIds.Any(string.IsNullOrWhiteSpace) ||
            string.IsNullOrWhiteSpace(query.ProfileId)) throw RagException.Scope();
        var terms = Terms(query.Query).Distinct().Take(64).ToArray();
        var match = string.Join(" OR ", terms.Select(t => $"\"{t}\""));
        await storage.ValidateSearchAsync(project, query, token);
        var shortQuery = string.Concat(query.Query.EnumerateRunes().Take(512));
        var q = Normalize(await embedding.EmbedQueryAsync(query.ProfileId, shortQuery, token));
        // Re-read the authorised version after the potentially long model call.
        var items = storage.FindAsync(project, query, match, q, DateTimeOffset.UtcNow, token, strict);
        return await RagReranker.RankAsync(items, query, terms, token);
    }

    public async Task<RagSnapshot> SnapshotAsync(string project, string chat, string query, RagSelectionV1 selection, CancellationToken token)
    {
        if (selection.Mode is not ("AUTO" or "STRICT")) throw RagException.Scope();
        var hits = await SearchCoreAsync(project, new(chat, query, selection.SourceIds, selection.ProfileId), selection.Mode == "STRICT", token);
        return new(selection.Mode, selection.ProfileId, selection.SourceIds, hits.Select(h => h.ChunkId).ToArray(),
            hits.FirstOrDefault()?.RetrievedAt ?? DateTimeOffset.UtcNow);
    }
}
