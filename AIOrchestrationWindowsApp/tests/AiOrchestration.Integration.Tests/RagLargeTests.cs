using System.IO.Compression;
using AiOrchestration.Application.Rag;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Rag;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Rag;
using AiOrchestration.Presentation;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed partial class RagTests
{
    [Theory]
    [InlineData("a.JPEG", 16, 32, 64)]
    [InlineData("a.png", 16, 32, 64)]
    [InlineData("a.pdf", 64, 128, 256)]
    [InlineData("a.docx", 32, 64, 128)]
    [InlineData("a.xlsx", 32, 64, 128)]
    [InlineData("a.pptx", 32, 64, 256)]
    [InlineData("a.txt", 4, 8, 16)]
    public void CapacityLimits(string name, int small, int regular, int large)
    {
        Assert.Equal(new[] { small, regular, large }, Enumerable.Range(0, 3)
            .Select(i => RagFiles.FileLimit(name, i) / RagFiles.MiB));
        Assert.Equal(large * RagFiles.MiB, RagFiles.FileLimit(name));
        Assert.Throws<ArgumentOutOfRangeException>(() => RagFiles.FileLimit(name, 3));
    }

    private sealed class Interrupted : IRagEmbedding
    {
        public RagModelV1[] Models() => [new("test", "model")];
        public int Calls { get; private set; }
        public Task<float[]> EmbedAsync(string profile, string text, CancellationToken token) =>
            ++Calls == 2 ? throw new OperationCanceledException() : Task.FromResult<float[]>([1, 0]);
    }

    private async Task<long> PendingCount()
    {
        using var db = new SqliteConnection(Connection);
        await db.OpenAsync();
        using var command = db.CreateCommand();
        command.CommandText = "select count(*) from rag_pending_vectors";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task InterruptedUpdateKeepsOldUntilResumeAndReusesOnlyUnchangedChunks()
    {
        var old = await Import("manual.txt", "旧版");
        string prefix = new string('a', 300) + "。\n";
        var text = prefix + new string('b', 300);
        var failed = new RagService(_store, new Interrupted());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => failed.ImportAsync(ProjectId,
            new(Chat, old.Name, text, "test", Guid.NewGuid().ToString("N")), old.Id, old.Version, default));
        Assert.Equal(2, await PendingCount());
        Assert.Equal(old, Assert.Single((await _service.ListAsync(ProjectId, Chat, default)).Sources));
        using var reopened = new Infrastructure.Persistence.SqliteConversationRepository(Connection);
        _service = new(reopened, _model);
        var next = await Import(old.Name, text, old);
        Assert.Equal(2, next.Chunks);
        Assert.Equal(2, _model.Calls);
        Assert.Equal(0, await PendingCount());
        var changed = await Import(old.Name, prefix + new string('c', 300), next);
        Assert.Equal(3, _model.Calls);
        Assert.Equal(3, changed.Version);
        await reopened.PrepareVectorsAsync(ProjectId, Request(old.Name, []), changed.Id, default);
        Assert.Equal(2, await PendingCount());
        await reopened.DeleteAsync(ProjectId, changed.Id, changed.Version, default);
        Assert.Equal(0, await PendingCount());
    }

    [Fact]
    public async Task PendingVectorsAreScopedExpireAndRecoverFromCorruption()
    {
        var item = await Import("old.txt", "資料");
        var input = Request(item.Name, []);
        Assert.Single(await _store.PrepareVectorsAsync(ProjectId, input, item.Id, default));
        Assert.Empty(await _store.PrepareVectorsAsync("prj_other", input, item.Id, default));
        Assert.Empty(await _store.PrepareVectorsAsync(ProjectId, input with { ProfileId = "other" }, item.Id, default));
        await Sql("update rag_pending_vectors set created_at='2000-01-01'");
        Assert.Empty(await _store.PrepareVectorsAsync(ProjectId, input, null, default));
        var remaining = Request("pending.txt", []);
        var key = RagDigest.Hash("本文");
        await _store.StageVectorsAsync(ProjectId, remaining, [new(key, [1, 0])], default);
        await Sql("update rag_pending_vectors set embedding=zeroblob(8)");
        Assert.Empty(await _store.PrepareVectorsAsync(ProjectId, remaining, null, default));
        await Import(remaining.Name, "本文");
        Assert.Equal(2, _model.Calls);
        Assert.Equal(0, await PendingCount());
    }

    [Fact]
    public async Task LargeTextLastPassageAndFullRankingMatchBoundedSearch()
    {
        var doc = await Import("long.txt", new string('x', 4_500_000) + "\n「末尾の原文」はここ。");
        Assert.True(doc.Chunks > 10000);
        Assert.InRange(_model.Calls, 2, 4);
        var query = new RagQueryV1(Chat, "「末尾の原文」", [doc.Id], "test", 20);
        var hits = await _service.SearchAsync(ProjectId, query, default);
        Assert.Contains("「末尾の原文」", hits[0].Text);
        var candidates = Enumerable.Range(0, 11000).Select(i => new RagCandidate(hits[0] with
        {
            ChunkId = $"chunk_{11000-i:D5}",
            Text = i >= 10989 ? "「末尾の原文」" : i >= 10900 ? "末尾の原文" : "本文"
        }, i % 23, i is >= 10000 and < 10020 ? i - 9999 : null)).ToArray();
        async IAsyncEnumerable<RagCandidate> Read()
        {
            await Task.CompletedTask;
            foreach (var candidate in candidates) yield return candidate;
        }
        var terms = RagService.Terms(query.Query).Distinct().ToArray();
        var full = candidates.OrderByDescending(c => c.Similarity).ThenBy(c => c.Hit.ChunkId, StringComparer.Ordinal).ToArray();
        Assert.Equal(RagReranker.Rank(full, query, terms, default),
            await RagReranker.RankAsync(Read(), query, terms, default));
        candidates[^1] = candidates[^1] with { Similarity = double.NaN };
        await Assert.ThrowsAsync<RagException>(() => RagReranker.RankAsync(Read(), query, terms, default));
    }

    [RagLocalFact]
    public async Task LargeBinaryUploadExceedsDefaultRequestLimitAndValidatesTextAndReplay()
    {
        var endpoint = Path.Combine(_root, "endpoint.json");
        var options = new LocalHostOptions(Connection, "document-import-session-token-at-least-32-bytes", endpointFilePath: endpoint);
        await using var host = await LocalHostApplication.BuildAsync(options,
            ["--Rag:ExecutablePath", Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!]);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        using var http = new HttpClient();
        var api = await LocalHostDiscovery.ConnectAsync(http, endpoint);
        using var vm = new KnowledgeViewModel(_ => Task.FromResult<IRagClient>(api), ProjectId, Chat, null);
        await vm.OpenAsync();
        vm.Model = vm.Models.Single(m => m.Name.Contains("接続試験"));
        var file = Path.Combine(_root, "large.docx");
        await File.WriteAllBytesAsync(file, Word("保存"));
        using (var archive = ZipFile.Open(file, ZipArchiveMode.Update))
        using (var data = archive.CreateEntry("word/media/filler.bin", CompressionLevel.NoCompression).Open())
        {
            byte[] buffer = new byte[RagFiles.MiB];
            for (int i = 0; i < 33; ++i) data.Write(buffer);
        }
        Assert.True(new FileInfo(file).Length > 32 * RagFiles.MiB);
        vm.Capacity = 0;
        await vm.ImportAsync(file, false);
        Assert.Empty(vm.Rows);
        vm.Capacity = 2;
        await vm.ImportAsync(file, false);
        Assert.Contains("1 件を登録", vm.Status);
        vm.Query = "保存";
        await vm.SearchAsync();
        Assert.Contains("日次保存", vm.Result);
        var meta = new RagUploadV1(Chat, "test.txt", vm.Model.Id, Guid.NewGuid().ToString("N"), null, null, 2);
        Task<RagSourceV1> Send(byte[] bytes) => api.UploadAsync(ProjectId, meta, null, new MemoryStream(bytes), default);
        await Assert.ThrowsAsync<LocalApiException>(() => Send([0xff]));
        var source = await Send("内容"u8.ToArray());
        Assert.Equal(source, await Send("内容"u8.ToArray()));
        var conflict = await Assert.ThrowsAsync<LocalApiException>(() => Send("変更"u8.ToArray()));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, conflict.StatusCode);
        await host.StopAsync();
    }
}
