using System.Security.Cryptography;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed partial class RagTests
{
    [Fact]
    public async Task ScanKeepsSourceMetadataAndOwnedVectorsWithinOneReadSnapshot()
    {
        _model.Vector = [1, 0];
        var a = await Import("first.txt", "# alpha\n# beta");
        _model.Vector = [0, 1];
        var b = await Import("second.txt", "# gamma\n# delta");
        var query = new RagQueryV1(Chat, "term", [a.Id, b.Id], "test");
        var now = DateTimeOffset.UnixEpoch;
        var rows = new List<RagCandidate>();
        await using (var cursor = _store.FindAsync(ProjectId, query, "", [1, 0], now, default).GetAsyncEnumerator())
        {
            Assert.True(await cursor.MoveNextAsync());
            rows.Add(cursor.Current);
            await Import(a.Name, "# replaced", a);
            while (await cursor.MoveNextAsync()) rows.Add(cursor.Current);
        }
        Assert.Equal(4, rows.Count);
        Assert.Equal(4, rows.Select(x => x.Hit.ChunkId).Distinct().Count());
        foreach (var row in rows)
        {
            var first = row.Hit.Text is "# alpha" or "# beta";
            var source = first ? a : b;
            Assert.Equal(source.Id, row.Hit.SourceId);
            Assert.Equal(source.Name, row.Hit.Name);
            Assert.Equal(source.Hash, row.Hit.Hash);
            Assert.Equal(source.Version, row.Hit.Version);
            Assert.Equal(RagDigest.Hash(row.Hit.Text), row.Hit.ChunkHash);
            Assert.Equal(now, row.Hit.RetrievedAt);
            Assert.Equal(first ? 1d : 0d, row.Similarity);
        }

        var current = await _store.FindAsync(ProjectId, query, "", [1, 0], now, default).ToArrayAsync();
        var updated = Assert.Single(current, item => item.Hit.SourceId == a.Id);
        Assert.Equal("# replaced", updated.Hit.Text);
        Assert.Equal(2, updated.Hit.Version);
        Assert.Equal(0d, updated.Similarity);
        await _store.DeleteAsync(ProjectId, b.Id, b.Version, default);
        await Assert.ThrowsAsync<RagException>(() => _service.SearchAsync(ProjectId, query, default));
    }

    [Fact]
    public async Task CorruptTextAfterValidDuplicateVectorsCannotProducePartialHits()
    {
        _model.Vector = Enumerable.Repeat(1f, 1024).ToArray();
        var source = await Import("many.txt", "# first\n# second\n# third");
        var query = new RagQueryV1(Chat, "first", [source.Id], "test", TopK: 1);
        Assert.Single(await _service.SearchAsync(ProjectId, query, default));
        await Sql("update rag_chunks set content='changed' where chunk_index=2");
        Assert.Equal("RAG_DATA", (await Assert.ThrowsAsync<RagException>(
            () => _service.SearchAsync(ProjectId, query, default))).Code);
    }

    [Fact]
    public async Task FtsRanksMatchLegacySqlWithExcludedSourcesAndStrictFilter()
    {
        string Lines(string prefix, int n) => string.Join('\n', Enumerable.Range(1, n)
            .Select(i => $"# {prefix}{i} 消火器" + (i % 3 == 0 ? " 消火器" : " 記録")));
        await Import("outside.txt", Lines("other", 80));
        var doc = await Import("inside.txt", Lines("selected", 65));
        await Sql($"update rag_chunks set locator='{RagHitV1.VisionLabel}' where chunk_index%3=0");
        var query = new RagQueryV1(Chat, "消火器", [doc.Id], "test");
        const string match = "\"消火\" OR \"火器\"";
        using var db = new SqliteConnection(Connection);
        await db.OpenAsync();
        foreach (bool strict in new[] { false, true })
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                select chunk_id from rag_fts where rag_fts match @match and rowid in (
                  select c.rowid from rag_chunks c join rag_documents d on d.id=c.document_id
                  where d.source_id=@source and (@strict=0 or instr(c.locator,@vision)<>1))
                order by rank,chunk_id limit 20
                """;
            cmd.Parameters.AddWithValue("@source", doc.Id);
            cmd.Parameters.AddWithValue("@strict", strict);
            cmd.Parameters.AddWithValue("@match", match);
            cmd.Parameters.AddWithValue("@vision", RagHitV1.VisionLabel);
            var expected = new List<string>();
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) expected.Add(reader.GetString(0));
            Assert.Equal(20, expected.Count);
            var items = await _store.FindAsync(ProjectId, query, match, [1, 0], DateTimeOffset.UnixEpoch, default, strict)
                .ToArrayAsync();
            Assert.Equal(strict ? 43 : 65, items.Length);
            Assert.All(items, item => Assert.Equal(doc.Id, item.Hit.SourceId));
            Assert.Equal(expected, items.Where(x => x.KeywordRank != null).OrderBy(x => x.KeywordRank)
                .Select(x => x.Hit.ChunkId));
        }
    }

    [Fact]
    public async Task FullDimensionScoresPreserveSequentialDoubleSumAndAreLocalToOneQuery()
    {
        var random = new Random(059);
        float[] Vector() => Enumerable.Range(0, 1024).Select(_ => random.NextSingle() - .5f).ToArray();
        var vectors = Enumerable.Range(0, 520).Select(_ => Vector()).ToArray();
        var parts = Enumerable.Range(0, 1040).Select(i => $"# index{i}").ToArray();
        var input = new RagImportV1(Chat, "normal.txt", string.Join('\n', parts), "test", Guid.NewGuid().ToString("N"));
        var pieces = parts.Select((text, i) => new RagPiece(text, $"L{i}", "", RagDigest.Hash(text))).ToArray();
        await _store.StageVectorsAsync(ProjectId, input,
            pieces.Select((x, i) => new RagVector(x.Hash, vectors[i % vectors.Length])).ToArray(), default);
        var doc = await _store.SaveAsync(ProjectId, input, null, 0, RagDigest.SourceHash(input), pieces, default);
        var query = new RagQueryV1(Chat, "term", [doc.Id], "test");
        foreach (var q in new[] { Vector(), Vector() })
        {
            int count = 0;
            await foreach (var item in _store.FindAsync(ProjectId, query, "", q, DateTimeOffset.UnixEpoch, default))
            {
                var vector = vectors[int.Parse(item.Hit.Locator.AsSpan(1)) % vectors.Length];
                double expected = 0;
                for (int i = 0; i < q.Length; i++) expected += q[i] * (double)vector[i];
                Assert.Equal(expected, item.Similarity);
                count++;
            }
            Assert.Equal(parts.Length, count);
        }
    }

    [Fact]
    public async Task DuplicateHashDoesNotHideCorruptionOrCancellation()
    {
        _model.Vector = Enumerable.Repeat(1f, 1024).ToArray();
        var source = await Import("same.txt", "# first\n# second\n# third");
        var query = new RagQueryV1(Chat, "first", [source.Id], "test");
        using var cancel = new CancellationTokenSource();
        await using (var cursor = _store.FindAsync(ProjectId, query, "", _model.Vector,
            DateTimeOffset.UnixEpoch, cancel.Token).GetAsyncEnumerator())
        {
            Assert.True(await cursor.MoveNextAsync());
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cursor.MoveNextAsync().AsTask());
        }
        const string last = " where chunk_id=(select id from rag_chunks where chunk_index=2)";
        await Sql("update rag_embeddings set embedding=zeroblob(4096)" + last);
        async Task Invalid() => Assert.Equal("RAG_DATA", (await Assert.ThrowsAsync<RagException>(() =>
            _service.SearchAsync(ProjectId, query, default))).Code);
        await Invalid();
        var bad = new byte[4096];
        BitConverter.GetBytes(float.NaN).CopyTo(bad, 0);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bad));
        await Sql($"update rag_embeddings set embedding=x'{Convert.ToHexString(bad)}',embedding_hash='{hash}'" + last);
        await Invalid();
        await Sql("update rag_embeddings set dimension=1,embedding=zeroblob(4)" + last);
        await Invalid();
    }
}
