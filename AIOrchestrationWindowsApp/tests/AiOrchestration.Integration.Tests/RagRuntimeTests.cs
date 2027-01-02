using AiOrchestration.Application.Ports;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Orchestrator.Worker;

namespace AiOrchestration.Integration.Tests;

public sealed class RagLocalFactAttribute : FactAttribute
{
    public RagLocalFactAttribute()
    {
        var exe = Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER");
        if (exe == null || !File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "qwen2.5-0.5b-instruct-q4_k_m.gguf")))
            Skip = "Requires local b10715 and Qwen2.5 0.5B fixture.";
    }
}

public sealed class WebWriterFactAttribute : FactAttribute
{
    public WebWriterFactAttribute()
    {
        if (!File.Exists(Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")) ||
            !File.Exists(Environment.GetEnvironmentVariable("AO_TEST_WEB_GGUF")))
            Skip = "Requires local llama-server and a Japanese instruction model.";
    }
}

public class RagRuntimeTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void JapaneseProfileUsesExactRepositoryAndOnlyFormatsQueries()
    {
        var qwen = new AiOrchestration.Contracts.Models.InstalledModelV1("one",
            "Qwen/Qwen3-Embedding-0.6B-GGUF", new('a', 40), "model.gguf", "Q8_0", 100);
        var other = qwen with { Id = "two", Repository = "other/Qwen3-Embedding-0.6B-GGUF" };
        var models = LocalRagEmbedding.Profiles([other, qwen, qwen with { CanLoad = false }]).ToArray();
        Assert.Equal(2, models.Length);
        Assert.Equal("last-one", models[0].Id);
        Assert.Contains("検索専用", models[0].Name);
        Assert.Equal("last-two", models[1].Id);
        Assert.Equal("model.gguf", models[1].Name);
        const string text = "「保存期間」は何日ですか？";
        Assert.Equal(text, LocalRagEmbedding.FormatInput(qwen.Repository, text, false));
        Assert.Equal("Instruct: Given a web search query, retrieve relevant passages that answer the query\nQuery: " + text,
            LocalRagEmbedding.FormatInput(qwen.Repository.ToLowerInvariant(), text, true));
        Assert.Equal(text, LocalRagEmbedding.FormatInput(other.Repository, text, true));
        Assert.Equal(text, LocalRagEmbedding.FormatInput(null, text, true));
    }

    private sealed class StartupProbe(Func<int, Exception?> failure) : ILocalModelRuntimeProbe
    {
        public int Calls { get; private set; }
        public Task<LocalModelRuntimeProbe> ProbeAsync(LocalModelProbeRequest request, CancellationToken token)
        {
            if (failure(++Calls) is { } error) throw error;
            return Task.FromResult(new LocalModelRuntimeProbe("healthy", request.ModelId, "test", null,
                new(false, false, false, [], 1), null));
        }
    }

    [Theory]
    [InlineData("rag-embedding")]
    [InlineData(LocalRagVision.Alias)]
    public async Task ColdStartupSurvivesConnectionRefusalAndProbeTimeout(string alias)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runtime = new StartupProbe(call => call switch
        {
            1 => new LocalModelRuntimeException("MODEL_RUNTIME_UNAVAILABLE", "", true, innerException: new HttpRequestException()),
            2 => new LocalModelRuntimeException("MODEL_TIMEOUT", "", true),
            _ => null
        });
        await RagRuntimeStartup.WaitAsync(runtime, alias, deadline.Token);
        Assert.Equal(3, runtime.Calls);
    }

    [Theory]
    [InlineData("MODEL_RUNTIME_UNAVAILABLE", true)]
    [InlineData("MODEL_TIMEOUT", false)]
    [InlineData("MODEL_RUNTIME_AUTHENTICATION_FAILED", false)]
    public async Task ExitedProcessOrFatalProbeStopsStartup(string code, bool retryable)
    {
        var error = new LocalModelRuntimeException(code, "", retryable);
        var runtime = new StartupProbe(call => call == 1 ? error : null);
        Assert.Same(error, await Assert.ThrowsAsync<LocalModelRuntimeException>(
            () => RagRuntimeStartup.WaitAsync(runtime, "rag-embedding", default)));
        Assert.Equal(1, runtime.Calls);
    }

    [Fact]
    public async Task StartupDeadlineWinsOverProbeTimeout()
    {
        using var deadline = new CancellationTokenSource();
        var runtime = new StartupProbe(_ =>
        {
            deadline.Cancel();
            return new LocalModelRuntimeException("MODEL_TIMEOUT", "", true);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RagRuntimeStartup.WaitAsync(runtime, LocalRagVision.Alias, deadline.Token));
        Assert.Equal(1, runtime.Calls);
    }

    [WebWriterFact]
    public async Task RealWebWriterUsesThirdPage()
    {
        var server = Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!;
        var model = Environment.GetEnvironmentVariable("AO_TEST_WEB_GGUF")!;
        var root = Path.Combine(Path.GetTempPath(), $"web-writer-{Guid.NewGuid():N}");
        int port;
        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }
        try
        {
            await using var runtime = new SwitchableRuntime(new(server, model, "web-writer", root, port,
                ContextSize: 4096, BatchThreads: 8, DisableBatchPolling: true), new(root), TimeSpan.FromSeconds(240));
            await runtime.StartAsync(default);
            var worker = new TaskGenerationExecutor(runtime, new(true, "web-writer", 256));
            var attempt = TaskGenerationExecutorTests.WebQuoteAttempt();
            var answer = await worker.ExecuteAsync("worker", "run_test", 1, attempt, DateTimeOffset.UtcNow, default);
            Assert.Null(answer.ErrorCode);
            Assert.Equal("succeeded", answer.Outcome);
            output.WriteLine("Synthetic example: {0}", answer.PublicOutput);
            Assert.Contains("12,345.67", answer.PublicOutput!.Replace("12345.67", "12,345.67"));
            Assert.Contains("15:30", answer.PublicOutput);
            Assert.Contains("15分", answer.PublicOutput);
            Assert.Contains("[W3]", answer.PublicOutput);
            Assert.DoesNotContain("87,654", answer.PublicOutput);
            Assert.DoesNotContain("999円", answer.PublicOutput);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [RagLocalFact]
    public async Task RealWriterWithReference()
    {
        var server = Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!;
        var gguf = Path.Combine(Path.GetDirectoryName(server)!, "qwen2.5-0.5b-instruct-q4_k_m.gguf");
        var root = Path.Combine(Path.GetTempPath(), $"rag-writer-{Guid.NewGuid():N}");
        int port;
        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }
        try
        {
            await using var runtime = new SwitchableRuntime(new(server, gguf, "rag-writer", root, port),
                new(root), TimeSpan.FromSeconds(60));
            await runtime.StartAsync(default);
            var worker = new TaskGenerationExecutor(runtime, new(true, "rag-writer", 128));
            var now = DateTimeOffset.UtcNow;
            var context = new RagContextV1("STRICT",
                [new("chunk", "src", "backup.md", 1, "hash", "hash", "L1", "日次保存は7世代です。", 1, now)]);
            var attempt = new WorkerTaskAttemptV1("att_test", "tsk_test", "answer", 1, "running", 1, now.AddMinutes(1),
                "general", "日次保存は何世代ですか？ 原文をそのまま引用し、末尾に [1] を付けてください。", ["Cite [1]"], "model_default")
            { Rag = context };
            var answer = await worker.ExecuteAsync("worker", "run_test", 1, attempt, now, default);
            Assert.Equal("succeeded", answer.Outcome);
            var published = RagEvidence.Verify(answer.PublicOutput!, context);
            output.WriteLine("Matched citations: {0}", published.Citations.Count);
            Assert.True(published.Body == RagEvidence.Unknown || Assert.Single(published.Citations).Exact);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [RagLocalFact]
    public async Task RealLocalEmbeddings()
    {
        var exe = Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER");
        await using var engine = new LocalRagEmbedding(new InstalledModelLibrary(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())), exe);
        var profile = Assert.Single(engine.Models());
        var a = await engine.EmbedAsync(profile.Id, "データベースのバックアップ", default);
        var b = await engine.EmbedAsync(profile.Id, "チャットの新規作成", default);
        Assert.True(a.Length > 0 && a.Length == b.Length && a.All(float.IsFinite));
        Assert.False(a.SequenceEqual(b));
    }
}
