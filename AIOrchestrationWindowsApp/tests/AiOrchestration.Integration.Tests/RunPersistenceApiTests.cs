using System.Net;
using System.Net.Http.Headers;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed class RunPersistenceApiTests
{
    private const string Token = "run-persistence-test-token-with-at-least-256-bits";

    [Fact]
    public async Task RunStartCommitsConversationSnapshotEventOutboxAndWorkOnce()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var (projectId, chatId) = await CreateChatAsync(client);
        var request = new AppendMessageRequestV1("user", "start", "internal", [])
        {
            ExecutionProfile = "quality",
            ReasoningMode = "disabled",
            ClientRequestId = "client-run-1",
        };

        var accepted = await client.AppendMessageAsync(chatId, 0, request, "run-start-once");
        var replay = await client.AppendMessageAsync(chatId, 0, request, "run-start-once");

        Assert.Equal(accepted.Value, replay.Value);
        Assert.Equal(HttpStatusCode.Accepted, await ReadStoredStatusAsync(database.ConnectionString, "run-start-once"));
        Assert.Equal("accepted", accepted.Value.State);
        Assert.Equal($"/api/v1/runs/{accepted.Value.RunId}/events", accepted.Value.EventsUrl);
        var run = await client.GetRunAsync(accepted.Value.RunId);
        Assert.Equal(projectId, run.Value.ProjectId);
        Assert.Equal("quality", run.Value.ExecutionProfile);
        Assert.Equal("disabled", run.Value.ReasoningMode);
        Assert.Equal(0, run.Value.Version);

        var counts = await ReadLifecycleCountsAsync(database.ConnectionString);
        Assert.Equal((1L, 1L, 1L, 1L, 1L, 1L), counts);
        Assert.Equal("queued", await ReadWorkStateAsync(database.ConnectionString, accepted.Value.RunId));
        Assert.True(await ReadLifecycleIntegrityAsync(database.ConnectionString, accepted.Value.RunId));
        Assert.Contains("\"run_id\"", await ReadStoredResponseAsync(database.ConnectionString, "run-start-once"), StringComparison.Ordinal);

        await host.StopAsync();
        await using var restarted = await StartHostAsync(database.ConnectionString);
        var restartedClient = new LocalApiClient(httpClient, GetApiAddress(restarted), Token);
        var restored = await restartedClient.GetRunAsync(accepted.Value.RunId);
        Assert.Equal("accepted", restored.Value.State);
    }

    [Fact]
    public async Task InvalidPromptAndStaleVersionDoNotCreateLifecycleRows()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var (_, chatId) = await CreateChatAsync(client);

        var invalid = await Assert.ThrowsAsync<LocalApiException>(() => client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "invalid", "internal", [])
            {
                SystemPromptVersionId = "spv_missing",
            },
            "invalid-prompt"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal((0L, 0L, 0L, 0L, 0L, 0L), await ReadLifecycleCountsAsync(database.ConnectionString));

        _ = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "winner", "internal", []),
            "winner");
        var stale = await Assert.ThrowsAsync<LocalApiException>(() => client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "stale", "internal", []),
            "stale"));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal((1L, 1L, 1L, 1L, 1L, 1L), await ReadLifecycleCountsAsync(database.ConnectionString));
    }

    [Fact]
    public async Task CancellationPersistsTerminalEventAndSseResumesInOrder()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var (_, chatId) = await CreateChatAsync(client);
        var accepted = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "cancel me", "internal", []),
            "cancel-start");

        using (var firstEventTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            await foreach (var runEvent in client.WatchRunEventsAsync(
                               accepted.Value.RunId,
                               cancellationToken: firstEventTimeout.Token))
            {
                Assert.Equal(1, runEvent.Sequence);
                Assert.Equal("run.accepted.v1", runEvent.EventType);
                break;
            }
        }

        var cancelled = await client.CancelRunAsync(accepted.Value.RunId, "cancel-once");
        var replay = await client.CancelRunAsync(accepted.Value.RunId, "cancel-once");
        Assert.Equal(cancelled.Value, replay.Value);
        Assert.Equal("cancelled", cancelled.Value.State);
        Assert.Equal(1, cancelled.Value.Version);

        var resumedEvents = new List<long>();
        using (var resumeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            await foreach (var runEvent in client.WatchRunEventsAsync(
                               accepted.Value.RunId,
                               1,
                               resumeTimeout.Token))
            {
                resumedEvents.Add(runEvent.Sequence);
                Assert.Equal("run.phase.changed.v1", runEvent.EventType);
            }
        }

        Assert.Equal([2L], resumedEvents);
        var allEvents = new List<long>();
        await foreach (var runEvent in client.WatchRunEventsAsync(accepted.Value.RunId))
        {
            allEvents.Add(runEvent.Sequence);
        }

        Assert.Equal([1L, 2L], allEvents);
        Assert.Equal("cancelled", await ReadWorkStateAsync(database.ConnectionString, accepted.Value.RunId));
        Assert.Equal((1L, 1L, 1L, 2L, 2L, 1L), await ReadLifecycleCountsAsync(database.ConnectionString));

        var terminal = await Assert.ThrowsAsync<LocalApiException>(() =>
            client.CancelRunAsync(accepted.Value.RunId, "cancel-after-terminal"));
        Assert.Equal(HttpStatusCode.Conflict, terminal.StatusCode);
        Assert.Equal("RUN_TERMINAL", terminal.Error.Code);
    }

    [Fact]
    public async Task AcceptedRunStreamEmitsHeartbeatAndRejectsInvalidCursor()
    {
        using var database = new TemporaryDatabase();
        var options = new LocalHostOptions(
            database.ConnectionString,
            Token,
            sseHeartbeatInterval: TimeSpan.FromMilliseconds(50),
            ssePollInterval: TimeSpan.FromMilliseconds(20));
        await using var host = await StartHostAsync(options);
        using var httpClient = new HttpClient { BaseAddress = GetApiAddress(host) };
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var (_, chatId) = await CreateChatAsync(client);
        var accepted = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "heartbeat", "internal", []),
            "heartbeat-start");

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"runs/{accepted.Value.RunId}/events?after_sequence=1");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(stream);
        string? line;
        do
        {
            line = await reader.ReadLineAsync(timeout.Token);
        }
        while (line is not null && !string.Equals(line, ": heartbeat", StringComparison.Ordinal));
        Assert.Equal(": heartbeat", line);

        using var invalid = new HttpRequestMessage(
            HttpMethod.Get,
            $"runs/{accepted.Value.RunId}/events?after_sequence=-1");
        invalid.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var invalidResponse = await httpClient.SendAsync(invalid);
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
    }

    private static async Task<(string ProjectId, string ChatId)> CreateChatAsync(LocalApiClient client)
    {
        var project = await client.CreateProjectAsync(new CreateProjectRequestV1("Runs"), $"project-{Guid.NewGuid():N}");
        var chat = await client.CreateChatAsync(
            project.Value.Id,
            new CreateChatRequestV1("Run chat"),
            $"chat-{Guid.NewGuid():N}");
        return (project.Value.Id, chat.Value.Id);
    }

    private static async Task<(long Messages, long Configs, long Runs, long Events, long Outbox, long Work)> ReadLifecycleCountsAsync(
        string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select
                (select count(*) from app_messages),
                (select count(*) from app_config_snapshots),
                (select count(*) from app_runs),
                (select count(*) from app_run_events),
                (select count(*) from ops_outbox_messages),
                (select count(*) from ops_work_items)
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5));
    }

    private static async Task<string> ReadWorkStateAsync(string connectionString, string runId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "select state from ops_work_items where run_id = @run_id";
        command.Parameters.AddWithValue("@run_id", runId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<HttpStatusCode> ReadStoredStatusAsync(string connectionString, string key)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "select response_status_code from ops_idempotency_records where idempotency_key = @key";
        command.Parameters.AddWithValue("@key", key);
        return (HttpStatusCode)Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ReadStoredResponseAsync(string connectionString, string key)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "select response_json from ops_idempotency_records where idempotency_key = @key";
        command.Parameters.AddWithValue("@key", key);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<bool> ReadLifecycleIntegrityAsync(string connectionString, string runId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select
                s.config_hash like 'sha256:%'
                and json_extract(s.config_json, '$.executionProfile') = 'quality'
                and e.payload = o.payload
                and json_extract(w.payload, '$.run_id') = r.id
            from app_runs r
            join app_config_snapshots s on s.id = r.config_snapshot_id
            join app_run_events e on e.run_id = r.id and e.sequence = 1
            join ops_outbox_messages o on o.aggregate_id = r.id and o.event_type = e.event_type
            join ops_work_items w on w.run_id = r.id
            where r.id = @run_id
            """;
        command.Parameters.AddWithValue("@run_id", runId);
        return Convert.ToInt32(await command.ExecuteScalarAsync()) == 1;
    }

    private static async Task<WebApplication> StartHostAsync(string connectionString) =>
        await StartHostAsync(new LocalHostOptions(connectionString, Token));

    private static async Task<WebApplication> StartHostAsync(LocalHostOptions options)
    {
        var app = await LocalHostApplication.BuildAsync(options);
        await app.StartAsync();
        return app;
    }

    private static Uri GetApiAddress(WebApplication app)
    {
        var root = new Uri(app.Urls.Single());
        return new Uri(root, "/api/v1/");
    }

    private sealed class TemporaryDatabase : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "ai-orchestration-run-tests",
            Guid.NewGuid().ToString("N"));

        public TemporaryDatabase()
        {
            Directory.CreateDirectory(_directory);
            ConnectionString = SqliteSchema.CreateConnectionString(Path.Combine(_directory, "runs.db"));
        }

        public string ConnectionString { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
