using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Infrastructure.Rag;

// Receives only the scoped, current candidates.
internal static class RagReranker
{
    private const int PoolSize = 20;
    private const double SentenceWeight = 0.015;
    private const double LiteralWeight = 0.018;
    // Even at phrase rank 20, a definition outranks a mention with all three rank-1 signals.
    private const double DefinitionWeight = 0.075;
    private static readonly char[] Boundaries = ['。', '！', '？', '!', '?', '.', '\n', '\r'];

    // Only the first 20 of each ranking can contribute to RRF. Preserve their exact cosine order.
    internal static async Task<RagHitV1[]> RankAsync(IAsyncEnumerable<RagCandidate> items,
        RagQueryV1 query, string[] terms, CancellationToken token)
    {
        var question = RagService.NormalizeText(query.Query);
        var focus = RagEvidence.QuotedFocus(question);
        bool definitions = focus is { } term && RagEvidence.IsDefinitionQuestion(question, term.Literal);
        var order = Comparer<RagCandidate>.Create((a, b) =>
        {
            int diff = b.Similarity.CompareTo(a.Similarity);
            return diff != 0 ? diff : StringComparer.Ordinal.Compare(a.Hit.ChunkId, b.Hit.ChunkId);
        });
        var vectors = new SortedSet<RagCandidate>(order);
        var defining = new SortedSet<RagCandidate>(order);
        var exact = new SortedSet<RagCandidate>(order);
        var other = new SortedSet<RagCandidate>(order);
        var keywords = new SortedSet<RagCandidate>(order);
        static void Keep(SortedSet<RagCandidate> set, RagCandidate value)
        {
            if (set.Count == PoolSize && set.Comparer.Compare(value, set.Max) >= 0) return;
            set.Add(value);
            if (set.Count > PoolSize) set.Remove(set.Max!);
        }
        await foreach (var item in items.WithCancellation(token))
        {
            token.ThrowIfCancellationRequested();
            if (!double.IsFinite(item.Similarity)) throw RagException.InvalidData();
            Keep(vectors, item);
            if (item.KeywordRank.HasValue) keywords.Add(item);
            if (focus is not { } phrase) continue;
            var text = RagService.NormalizeText(item.Hit.Text);
            if (!text.Contains(phrase.Value, StringComparison.Ordinal)) continue;
            if (definitions && !item.Hit.IsVision && RagEvidence.ContainsDefinition(text, phrase)) Keep(defining, item);
            else if (text.Contains(phrase.Literal, StringComparison.Ordinal)) Keep(exact, item);
            else Keep(other, item);
        }
        vectors.UnionWith(defining);
        vectors.UnionWith(keywords);
        vectors.UnionWith(exact);
        vectors.UnionWith(other);
        return Rank(vectors.ToArray(), query, terms, token);
    }

    public static RagHitV1[] Rank(RagCandidate[] ranked, RagQueryV1 query, string[] terms, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var question = RagService.NormalizeText(query.Query);
        var focus = RagEvidence.QuotedFocus(question);
        bool definitions = focus is { } termFocus && RagEvidence.IsDefinitionQuestion(question, termFocus.Literal);
        var phrases = PhraseRanks(ranked, focus, definitions, token);
        var pool = new List<RagHitV1>();
        for (int i = 0; i < ranked.Length; i++)
        {
            var item = ranked[i];
            double score = i < PoolSize ? Reciprocal(i + 1) : 0;
            if (item.KeywordRank is int rank) score += Reciprocal(rank);
            if (phrases.TryGetValue(item.Hit.ChunkId, out int phraseRank)) score += Reciprocal(phraseRank);
            if (score > 0) pool.Add(item.Hit with { Score = score });
        }

        // Count each matching term at most once per sentence and once per candidate for IDF.
        var vocabulary = terms.ToHashSet(StringComparer.Ordinal);
        var frequency = new Dictionary<string, int>(StringComparer.Ordinal);
        var passages = new List<(RagHitV1 Hit, string[][] Sentences)>();
        foreach (var hit in pool)
        {
            token.ThrowIfCancellationRequested();
            var sentences = hit.Text.Split(Boundaries, StringSplitOptions.RemoveEmptyEntries)
                .Select(sentence => RagService.Terms(sentence).Where(vocabulary.Contains).Distinct().ToArray())
                .Where(words => words.Length > 0).ToArray();
            foreach (var term in sentences.SelectMany(words => words).Distinct())
                frequency[term] = frequency.GetValueOrDefault(term) + 1;
            passages.Add((hit, sentences));
        }
        var weights = frequency.ToDictionary(pair => pair.Key,
            pair => 1 + Math.Log((pool.Count + 1d) / (pair.Value + 1d)));
        double total = weights.Values.Sum();
        var results = new List<RagHitV1>(pool.Count);
        foreach (var (hit, sentences) in passages)
        {
            token.ThrowIfCancellationRequested();
            double best = 0;
            foreach (var words in sentences)
                best = Math.Max(best, words.Sum(word => weights[word]));
            var score = hit.Score + (total > 0 ? SentenceWeight * best / total : 0);
            if (focus is { } phrase)
            {
                var text = RagService.NormalizeText(hit.Text);
                if (text.Contains(phrase.Literal, StringComparison.Ordinal)) score += LiteralWeight;
                if (definitions && !hit.IsVision && RagEvidence.ContainsDefinition(text, phrase)) score += DefinitionWeight;
            }
            results.Add(hit with { Score = score });
        }
        return results.OrderByDescending(x => x.Score).ThenBy(x => x.ChunkId, StringComparer.Ordinal)
            .Take(query.TopK).ToArray();
    }

    private static double Reciprocal(int rank) => 1d / (60 + rank);

    // A quoted term may be missing from both top-20 lists. Preserve cosine order inside each group.
    private static Dictionary<string, int> PhraseRanks(RagCandidate[] ranked,
        (string Value, string Literal)? focus, bool definitions, CancellationToken token)
    {
        if (focus is not { } phrase) return [];
        var defining = new List<string>();
        var exact = new List<string>();
        var other = new List<string>();
        foreach (var item in ranked)
        {
            token.ThrowIfCancellationRequested();
            var text = RagService.NormalizeText(item.Hit.Text);
            if (!text.Contains(phrase.Value, StringComparison.Ordinal)) continue;
            if (definitions && !item.Hit.IsVision && RagEvidence.ContainsDefinition(text, phrase))
            {
                defining.Add(item.Hit.ChunkId);
                if (defining.Count == PoolSize) break;
            }
            else if (text.Contains(phrase.Literal, StringComparison.Ordinal))
            {
                if (exact.Count < PoolSize) exact.Add(item.Hit.ChunkId);
                if (!definitions && exact.Count == PoolSize) break;
            }
            else if (other.Count < PoolSize) other.Add(item.Hit.ChunkId);
        }
        return defining.Concat(exact).Concat(other).Take(PoolSize).Select((id, i) => (id, rank: i + 1))
            .ToDictionary(x => x.id, x => x.rank, StringComparer.Ordinal);
    }
}
