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

    [Fact]
    public async Task StartupRestoresRecentSequencesWithoutReadingLockedHistory()
    {
        using var files = new TemporaryHostFiles();
        var path = WriteLog(files, "20260101",
            string.Join("\r\n", Enumerable.Range(1, 4000).Select(n => LogLine(n))) + "\r\n");
        using var store = new RedactedLogStore(files.LogDirectory, capacity: 3);
        using var history = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        history.Lock(0, 65536);
        try
        {
            await Task.WhenAll(store.InitializeAsync(), store.InitializeAsync());
            var page = store.Query(new ApplicationLogQueryV1());
            Assert.Equal(new long[] { 3998, 3999, 4000 }, page.Items.Select(item => item.Sequence));
        }
        finally
        {
            history.Unlock(0, 65536);
        }
    }

    [Fact]
    public async Task StartupMergesDateRollbackAndSkipsInvalidLinesAcrossBlocks()
    {
        using var files = new TemporaryHostFiles();
        WriteLog(files, "20260102", "\uFEFF" + LogLine(2) + "\n" + LogLine(4) + "\n" + LogLine(6));
        var last = LogLine(7, "日本語 token=private");
        var suffix = last[last.IndexOf('日')..] + "\n";
        // Force the start of the final block into the middle of the first UTF-8 character.
        var padding = 65536 + 1 - System.Text.Encoding.UTF8.GetByteCount(suffix);
        var contents = LogLine(1) + "\n" + LogLine(5) + "\n" + new string('x', 140000)
            + "\n{}\n{\"sequence\":99,\"level\":null}\n" + last + "\n" + new string('{', padding);
        var path = WriteLog(files, "20260101", contents);
        using var store = new RedactedLogStore(files.LogDirectory, capacity: 4);
        await store.InitializeAsync();

        var page = store.Query(new ApplicationLogQueryV1());
        Assert.Equal(new long[] { 4, 5, 6, 7 }, page.Items.Select(item => item.Sequence));
        Assert.Equal("日本語 token=[redacted]", page.Items[^1].Message);
        Assert.Equal(contents, File.ReadAllText(path));
        var added = await store.AppendAsync(new RedactedLogWrite(
            DateTimeOffset.UnixEpoch, "information", "test", "append", "safe"));
        Assert.Equal(8, added.Sequence);
        Assert.Equal(8, Assert.Single(store.Query(new ApplicationLogQueryV1(AfterSequence: 7)).Items).Sequence);
    }

    [Fact]
    public async Task FailedStartupPublishesNothingAndCanRetryAfterAccessIsRepaired()
    {
        using var files = new TemporaryHostFiles();
        WriteLog(files, "20260102", LogLine(2));
        var unprotected = Path.Combine(files.LogDirectory, "host-20260101.jsonl");
        File.WriteAllText(unprotected, "\uFEFF" + LogLine(3));
        using var store = new RedactedLogStore(files.LogDirectory, capacity: 1);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.InitializeAsync(canceled.Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.InitializeAsync());
        Assert.Empty(store.Query(new ApplicationLogQueryV1()).Items);
        CurrentUserFileAccess.ProtectFile(unprotected);
        await store.InitializeAsync();
        Assert.Equal(3, Assert.Single(store.Query(new ApplicationLogQueryV1()).Items).Sequence);
    }

    [Fact]
    public async Task StartupAndAppendOnlyNeedTheTailUntilFirstHistoryQuery()
    {
        using var files = new TemporaryHostFiles();
        var path = WriteLog(files, "20260101",
            string.Join("\n", Enumerable.Range(1, 4000).Select(n => LogLine(n))) + "\n");
        WriteLog(files, "20260102", LogLine(3000) + "\n");
        using var store = new RedactedLogStore(files.LogDirectory);
        using var history = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        // Only the final 4 KiB are available at startup, even though capacity exceeds history.
        var lockedLength = history.Length - 4096;
        history.Lock(0, lockedLength);
        try
        {
            await store.InitializeAsync();
            var added = await store.AppendAsync(new RedactedLogWrite(
                DateTimeOffset.UnixEpoch, "information", "test", "appended", "safe"));
            Assert.Equal(4001, added.Sequence);
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.QueryAsync(new ApplicationLogQueryV1(), canceled.Token));
            await Assert.ThrowsAsync<IOException>(() => store.QueryAsync(new ApplicationLogQueryV1()));
        }
        finally
        {
            history.Unlock(0, lockedLength);
        }

        var first = store.QueryAsync(new ApplicationLogQueryV1(Limit: 1));
        var end = store.QueryAsync(new ApplicationLogQueryV1(AfterSequence: 3998));
        var next = store.AppendAsync(new RedactedLogWrite(
            DateTimeOffset.UnixEpoch, "information", "test", "concurrent", "safe"));
        Assert.Equal(1, Assert.Single((await first).Items).Sequence);
        Assert.Equal(new long[] { 3999, 4000, 4001 }, (await end).Items.Take(3).Select(r => r.Sequence));
        Assert.Equal(4002, (await next).Sequence);
        var final = await store.QueryAsync(new ApplicationLogQueryV1(AfterSequence: 3998));
        Assert.Equal(new long[] { 3999, 4000, 4001, 4002 }, final.Items.Select(r => r.Sequence));
    }

    [Fact]
    public async Task FirstHistoryReadRechecksPermissionsAndRetainsTheConfiguredWindow()
    {
        using var files = new TemporaryHostFiles();
        WriteLog(files, "20260101", string.Join("\n", LogLine(1), LogLine(2), LogLine(3)));
        using var store = new RedactedLogStore(files.LogDirectory, capacity: 3);
        await store.InitializeAsync();
        await store.AppendAsync(new RedactedLogWrite(
            DateTimeOffset.UnixEpoch, "information", "test", "new", "safe"));
        var unprotected = Path.Combine(files.LogDirectory, "host-20260102.jsonl");
        File.WriteAllText(unprotected, "");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.QueryAsync(new ApplicationLogQueryV1()));
        CurrentUserFileAccess.ProtectFile(unprotected);
        var page = await store.QueryAsync(new ApplicationLogQueryV1());
        Assert.Equal(new long[] { 2, 3, 4 }, page.Items.Select(item => item.Sequence));
    }

    private static string LogLine(int sequence, string message = "sample") =>
        $$"""{"sequence":{{sequence}},"level":"information","component":"test","eventId":"startup","message":"{{message}}"}""";

    private static string WriteLog(TemporaryHostFiles files, string date, string contents)
    {
        CurrentUserFileAccess.EnsureProtectedDirectory(files.LogDirectory);
        var path = Path.Combine(files.LogDirectory, $"host-{date}.jsonl");
        File.WriteAllText(path, contents);
        CurrentUserFileAccess.ProtectFile(path);
        return path;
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
