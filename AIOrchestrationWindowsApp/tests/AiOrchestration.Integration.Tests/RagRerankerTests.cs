using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Integration.Tests;

public sealed partial class RagTests
{
    [Fact]
    public async Task DefinitionSurvivesMoreThanTwentyLiteralMentionsAndKeepsTheOriginalEvidence()
    {
        var ids = new List<string>();
        for (int i = 0; i < 24; i++)
            ids.Add((await Import($"log{i}.txt", $"別館{i}の「保守対象機器」を点検した。")).Id);
        _model.Vector = [0, 1];
        const string definition = "保守対象機器とは、対象表に登録した機器をいう。";
        var rule = await Import("rules.txt", "説明。\n" + definition);
        _model.Vector = [1, 0];
        const string prompt = "「保守対象機器」とは何ですか。一文を引用してください。";
        var query = new RagQueryV1(Chat, prompt, [.. ids, rule.Id], "test");
        var hits = await _service.SearchAsync(ProjectId, query, default);
        Assert.Equal(rule.Id, hits[0].SourceId);
        Assert.True(hits[0].Score > hits[1].Score);
        Assert.Equal(hits[0].ChunkId, Assert.Single(await _service.SearchAsync(
            ProjectId, query with { TopK = 1 }, default)).ChunkId);
        var snapshot = await _service.SnapshotAsync(ProjectId, Chat, prompt, new("STRICT", query.SourceIds, "test"), default);
        Assert.Equal(hits.Select(h => h.ChunkId), snapshot.ChunkIds);
        RagEvidence.FormatForAnswer(new("STRICT", hits), prompt, out var quote);
        Assert.Equal(new RagEvidence.QuoteCandidate(1, definition), quote);
        Assert.DoesNotContain(await _service.SearchAsync(ProjectId, query with { SourceIds = [.. ids] }, default),
            hit => hit.SourceId == rule.Id);
        Assert.NotEqual(rule.Id, (await _service.SearchAsync(ProjectId,
            query with { Query = "「保守対象機器」を点検した場所は？" }, default))[0].SourceId);
    }

    [Fact]
    public async Task RerankFindsWholeSentenceBeforeLimitingAndFreezesTheSameOrder()
    {
        var fragmented = await Import("index.txt", "「鍵の保管場所」\n返却期限。返却期限。返却期限。");
        _model.Vector = [0, 1];
        const string full = "「鍵の保管場所」と返却期限を台帳に記入する。";
        var together = await Import("rule.txt", full);
        _model.Vector = [1, 0];
        string[] ids = [fragmented.Id, together.Id];
        var query = new RagQueryV1(Chat, "「鍵の保管場所」と返却期限", ids, "test");
        var hits = await _service.SearchAsync(ProjectId, query, default);
        Assert.Equal(together.Id, hits[0].SourceId);
        Assert.Equal(full, hits[0].Text);
        Assert.True(hits[0].Score > hits[1].Score);
        var one = Assert.Single(await _service.SearchAsync(ProjectId, query with { TopK = 1 }, default));
        Assert.Equal(hits[0].ChunkId, one.ChunkId);
        Assert.Equal(hits[0].Score, one.Score);
        foreach (var mode in new[] { "STRICT", "AUTO" })
        {
            var snapshot = await _service.SnapshotAsync(ProjectId, Chat, query.Query, new(mode, ids, "test"), default);
            Assert.Equal(hits.Select(h => h.ChunkId), snapshot.ChunkIds);
        }
        var citation = Assert.Single(RagEvidence.Verify(full + " [1]", new("STRICT", hits)).Citations);
        Assert.Equal(together.Id, citation.Hit.SourceId);
        Assert.Equal(hits[0].ChunkHash, citation.Hit.ChunkHash);
    }

    [Fact]
    public async Task RerankRecoversQuotedPhraseOutsideBothPoolsOnlyWhenSelected()
    {
        var others = new List<string>();
        for (var i = 0; i < 21; i++)
            others.Add((await Import($"other{i}.txt", "beta alpha x beta alpha")).Id);
        _model.Vector = [0, 1];
        const string original = "「ＡＬＰＨＡ ＢＥＴＡ」";
        var exact = await Import("exact.txt", original + "。" + new string('あ', 430));
        _model.Vector = [1, 0];
        var query = new RagQueryV1(Chat, "alpha beta", [.. others, exact.Id], "test", 20);
        var ordinary = await _service.SearchAsync(ProjectId, query, default);
        Assert.Equal(20, ordinary.Length);
        Assert.DoesNotContain(ordinary, hit => hit.SourceId == exact.Id);
        var quoted = query with { Query = "「alpha beta」", TopK = 1 };
        var recovered = Assert.Single(await _service.SearchAsync(ProjectId, quoted, default));
        Assert.Equal(exact.Id, recovered.SourceId);
        Assert.StartsWith(original, recovered.Text);
        var restricted = quoted with { SourceIds = others.ToArray() };
        Assert.DoesNotContain(await _service.SearchAsync(ProjectId, restricted, default), hit => hit.SourceId == exact.Id);
        await _store.DeleteAsync(ProjectId, exact.Id, exact.Version, default);
        await Assert.ThrowsAsync<RagException>(() => _service.SearchAsync(ProjectId, quoted, default));
    }

    [Fact]
    public async Task RerankWeightsLiteralButRetainsHybridSupportForCommonPhrases()
    {
        // All of these are valid phrase matches irrespective of typography.
        var ids = new List<string>();
        for (var i = 0; i < 21; i++)
            ids.Add((await Import($"copy{i}.txt", "alpha beta alpha beta")).Id);
        _model.Vector = [0, 1];
        var literal = await Import("literal.txt", "「ＡＬＰＨＡ ＢＥＴＡ」。" + new string('あ', 430));
        _model.Vector = [1, 0];
        var query = new RagQueryV1(Chat, "「alpha beta」", [ids[0], literal.Id], "test", 1);
        Assert.Equal(literal.Id, Assert.Single(await _service.SearchAsync(ProjectId, query, default)).SourceId);
        var many = await _service.SearchAsync(ProjectId, query with { SourceIds = [.. ids, literal.Id], TopK = 20 }, default);
        Assert.Equal(20, many.Length);
        Assert.All(many, hit => Assert.Contains("alpha beta", hit.Text.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant()));
        Assert.Equal(1d / 61 + 1d / 61 + 1d / 62 + 0.015, many[0].Score, 10);
    }

    [Fact]
    public async Task RerankRewardsCooccurrenceWithoutQuotesAndKeepsVectorOnlyRanking()
    {
        var first = await Import("a.txt", "alpha alpha alpha. beta beta beta.");
        _model.Vector = [0, 1];
        var second = await Import("b.txt", "alpha beta");
        _model.Vector = [1, 0];
        var query = new RagQueryV1(Chat, "alpha beta", [first.Id, second.Id], "test");
        var hits = await _service.SearchAsync(ProjectId, query, default);
        Assert.Equal(second.Id, hits[0].SourceId);
        foreach (var text in new[] { "???", "unrelated", "「unmatched" })
        {
            var vector = await _service.SearchAsync(ProjectId, query with { Query = text }, default);
            Assert.Equal(first.Id, vector[0].SourceId);
            Assert.Equal(1d / 61, vector[0].Score);
            Assert.Equal(1d / 62, vector[1].Score);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.SearchAsync(ProjectId, query, new CancellationToken(true)));
    }
}
