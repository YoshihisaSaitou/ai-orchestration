using AiOrchestration.Client;
using AiOrchestration.Contracts.Operations;
using AiOrchestration.Contracts.Security;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Infrastructure.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace AiOrchestration.Integration.Tests;

public sealed class LogApiTests
{
    private const string Token = "integration-test-session-token-with-more-than-32-bytes";

    [Fact]
    public async Task TypedQueryFiltersAndReturnsOnlyDefensivelyRedactedRecords()
    {
        using var files = new TemporaryHostFiles();
        await using var host = await StartHostAsync(files);
        var store = host.Services.GetRequiredService<IRedactedLogStore>();
        var now = DateTimeOffset.UtcNow;
        await store.AppendAsync(new RedactedLogWrite(
            now,
            "warning",
            "worker",
            "tool.failed",
            "Bearer secret-value password=hunter2 system prompt=hidden reasoning=private image_bytes=raw https://user:pass@example.test/file?X-Amz-Signature=signed hf_abcdefghijklmno",
            "cor_match",
            RunId: "run_1",
            ErrorCode: "TOOL_FAILED"));
        await store.AppendAsync(new RedactedLogWrite(
            now,
            "information",
            "host",
            "request.ok",
            "Safe informational event.",
            "cor_other"));

        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var response = await client.QueryLogsAsync(new ApplicationLogQueryV1(
            "warning",
            now.AddMinutes(-1),
            "cor_match",
            "worker",
            0,
            10));

        var record = Assert.Single(response.Value.Items);
        Assert.Equal("warning", record.Level);
        Assert.Equal("worker", record.Component);
        Assert.Equal("cor_match", record.CorrelationId);
        Assert.DoesNotContain("secret-value", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("raw", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("user:pass", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("signed", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hf_abcdefghijklmno", record.Message, StringComparison.Ordinal);
        Assert.Contains("[redacted]", record.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypedFollowResumesStrictlyAfterCursor()
    {
        using var files = new TemporaryHostFiles();
        await using var host = await StartHostAsync(files);
        var store = host.Services.GetRequiredService<IRedactedLogStore>();
        var first = await store.AppendAsync(new RedactedLogWrite(
            DateTimeOffset.UtcNow,
            "warning",
            "worker",
            "first",
            "First event.",
            "cor_follow"));
        var second = await store.AppendAsync(new RedactedLogWrite(
            DateTimeOffset.UtcNow,
            "error",
            "worker",
            "second",
            "Second event.",
            "cor_follow"));

        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var events = client.WatchLogEventsAsync(
                new ApplicationLogQueryV1(
                    "warning",
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    "cor_follow",
                    "worker",
                    first.Sequence,
                    200),
                cancellation.Token)
            .GetAsyncEnumerator(cancellation.Token);

        Assert.True(await events.MoveNextAsync());
        Assert.Equal(second.Sequence, events.Current.Sequence);
        Assert.Equal("second", events.Current.EventId);
    }

    [Fact]
    public async Task ProtectedJsonlIsRestoredWithMonotonicSequence()
    {
        using var files = new TemporaryHostFiles();
        long sequence;
        await using (var firstHost = await StartHostAsync(files))
        {
            var store = firstHost.Services.GetRequiredService<IRedactedLogStore>();
            sequence = (await store.AppendAsync(new RedactedLogWrite(
                DateTimeOffset.UtcNow,
                "error",
                "host",
                "persisted",
                "token=persisted-secret",
                "cor_persist"))).Sequence;
        }

        Assert.All(Directory.EnumerateFiles(files.LogDirectory, "host-*.jsonl"), path =>
            Assert.True(CurrentUserFileAccess.IsProtectedFileForCurrentUser(path)));

        await using var restartedHost = await StartHostAsync(files);
        var restartedStore = restartedHost.Services.GetRequiredService<IRedactedLogStore>();
        var restored = Assert.Single(restartedStore.Query(new ApplicationLogQueryV1(
            "error",
            CorrelationId: "cor_persist")).Items);
        Assert.Equal(sequence, restored.Sequence);
        Assert.DoesNotContain("persisted-secret", restored.Message, StringComparison.Ordinal);

        var appended = await restartedStore.AppendAsync(new RedactedLogWrite(
            DateTimeOffset.UtcNow,
            "error",
            "host",
            "after-restart",
            "Safe event."));
        Assert.True(appended.Sequence > sequence);
    }

    private static async Task<WebApplication> StartHostAsync(TemporaryHostFiles files)
    {
        var options = new LocalHostOptions(
            files.ConnectionString,
            Token,
            endpointFilePath: files.EndpointPath,
            sseHeartbeatInterval: TimeSpan.FromMilliseconds(50),
            ssePollInterval: TimeSpan.FromMilliseconds(10),
            logDirectoryPath: files.LogDirectory);
        var app = await LocalHostApplication.BuildAsync(options);
        await app.StartAsync();
        return app;
    }

    private static Uri GetApiAddress(WebApplication app) =>
        new(new Uri(app.Urls.Single()), "/api/v1/");

    private sealed class TemporaryHostFiles : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "ai-orchestration-log-tests",
            Guid.NewGuid().ToString("N"));

        public TemporaryHostFiles()
        {
            Directory.CreateDirectory(_directory);
            ConnectionString = SqliteSchema.CreateConnectionString(Path.Combine(_directory, "app.db"));
            EndpointPath = Path.Combine(_directory, "endpoint.json");
            LogDirectory = Path.Combine(_directory, "logs");
        }

        public string ConnectionString { get; }

        public string EndpointPath { get; }

        public string LogDirectory { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
