using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
using AiOrchestration.Domain.Orchestration;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed class OutboxDispatcherTests
{
    private const string Token = "outbox-dispatch-integration-test-token";
    private static readonly DateTimeOffset Now = new(2026, 8, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SuccessfulDeliveryMarksOnlyProcessedStateAndIncrementsAttempt()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        await InsertOutboxAsync(database.ConnectionString, "out_success", Now);
        using var repository = new SqliteConversationRepository(database.ConnectionString);
        var sink = new RecordingSink();
        var dispatcher = new OutboxDispatcher(repository, sink, new MutableClock(Now));

        Assert.True(await dispatcher.DispatchNextAsync(default));

        var state = await ReadStateAsync(database.ConnectionString, "out_success");
        Assert.NotNull(state.ProcessedAt);
        Assert.Null(state.FailedAt);
        Assert.Equal(1, state.AttemptCount);
        Assert.Null(state.LastError);
        Assert.Equal(["out_success"], sink.MessageIds);
    }

    [Fact]
    public async Task DueMessagesUseAvailableCreatedAndIdOrdering()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        await InsertOutboxAsync(database.ConnectionString, "out_second", Now.AddSeconds(-1), Now.AddMinutes(-2));
        await InsertOutboxAsync(database.ConnectionString, "out_first_b", Now.AddSeconds(-2), Now.AddMinutes(-1));
        await InsertOutboxAsync(database.ConnectionString, "out_first_a", Now.AddSeconds(-2), Now.AddMinutes(-1));
        using var repository = new SqliteConversationRepository(database.ConnectionString);
        var sink = new RecordingSink();
        var dispatcher = new OutboxDispatcher(repository, sink, new MutableClock(Now));

        Assert.True(await dispatcher.DispatchNextAsync(default));
        Assert.True(await dispatcher.DispatchNextAsync(default));
        Assert.True(await dispatcher.DispatchNextAsync(default));

        Assert.Equal(["out_first_a", "out_first_b", "out_second"], sink.MessageIds);
    }

    [Fact]
    public async Task CancellationBeforeDeliveryLeavesDurableStateUnchanged()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        await InsertOutboxAsync(database.ConnectionString, "out_cancel", Now);
        using var repository = new SqliteConversationRepository(database.ConnectionString);
        var sink = new RecordingSink();
        var dispatcher = new OutboxDispatcher(repository, sink, new MutableClock(Now));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            dispatcher.DispatchNextAsync(cancellation.Token));

        var state = await ReadStateAsync(database.ConnectionString, "out_cancel");
        Assert.Null(state.ProcessedAt);
        Assert.Null(state.FailedAt);
        Assert.Equal(0, state.AttemptCount);
        Assert.Empty(sink.MessageIds);
    }

    [Fact]
    public async Task RetryableFailureUsesOneAndFiveSecondBackoffThenPersistsTerminalFailure()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        await InsertOutboxAsync(database.ConnectionString, "out_retry", Now);
        using var repository = new SqliteConversationRepository(database.ConnectionString);
        var clock = new MutableClock(Now);
        var dispatcher = new OutboxDispatcher(repository, new AlwaysFailingSink(retryable: true), clock);

        Assert.True(await dispatcher.DispatchNextAsync(default));
        var first = await ReadStateAsync(database.ConnectionString, "out_retry");
        Assert.Equal(Now.AddSeconds(1), first.AvailableAt);
        Assert.Equal(1, first.AttemptCount);
        Assert.Null(first.FailedAt);
        Assert.False(await dispatcher.DispatchNextAsync(default));

        clock.UtcNow = Now.AddSeconds(1);
        Assert.True(await dispatcher.DispatchNextAsync(default));
        var second = await ReadStateAsync(database.ConnectionString, "out_retry");
        Assert.Equal(Now.AddSeconds(6), second.AvailableAt);
        Assert.Equal(2, second.AttemptCount);
        Assert.Null(second.FailedAt);

        clock.UtcNow = Now.AddSeconds(6);
        Assert.True(await dispatcher.DispatchNextAsync(default));
        var third = await ReadStateAsync(database.ConnectionString, "out_retry");
        Assert.Null(third.ProcessedAt);
        Assert.Equal(Now.AddSeconds(6), third.FailedAt);
        Assert.Equal(3, third.AttemptCount);
        Assert.Equal("OUTBOX_TEST_FAILURE", third.LastError);

        using var restartedRepository = new SqliteConversationRepository(database.ConnectionString);
        var restarted = new OutboxDispatcher(restartedRepository, new RecordingSink(), clock);
        Assert.False(await restarted.DispatchNextAsync(default));
    }

    [Fact]
    public async Task NonRetryableFailureIsTerminalWithoutFalseSuccess()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        await InsertOutboxAsync(database.ConnectionString, "out_permanent", Now);
        using var repository = new SqliteConversationRepository(database.ConnectionString);
        var dispatcher = new OutboxDispatcher(
            repository,
            new AlwaysFailingSink(retryable: false),
            new MutableClock(Now));

        Assert.True(await dispatcher.DispatchNextAsync(default));

        var state = await ReadStateAsync(database.ConnectionString, "out_permanent");
        Assert.Null(state.ProcessedAt);
        Assert.Equal(Now, state.FailedAt);
        Assert.Equal(1, state.AttemptCount);
        Assert.Equal("OUTBOX_TEST_FAILURE", state.LastError);
    }

    [Fact]
    public async Task CrashAfterDeliveryBeforeAcknowledgementReplaysSameMessageIdAfterRestart()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        await InsertOutboxAsync(database.ConnectionString, "out_replay", Now);
        using var firstRepository = new SqliteConversationRepository(database.ConnectionString);
        var firstSink = new RecordingSink();
        var crashingRepository = new AcknowledgementCrashRepository(firstRepository);
        var firstDispatcher = new OutboxDispatcher(crashingRepository, firstSink, new MutableClock(Now));

        await Assert.ThrowsAsync<InvalidOperationException>(() => firstDispatcher.DispatchNextAsync(default));
        Assert.Equal(["out_replay"], firstSink.MessageIds);
        var pending = await ReadStateAsync(database.ConnectionString, "out_replay");
        Assert.Null(pending.ProcessedAt);
        Assert.Equal(0, pending.AttemptCount);

        using var restartedRepository = new SqliteConversationRepository(database.ConnectionString);
        var restartedSink = new RecordingSink();
        var restartedDispatcher = new OutboxDispatcher(restartedRepository, restartedSink, new MutableClock(Now));
        Assert.True(await restartedDispatcher.DispatchNextAsync(default));
        Assert.Equal(["out_replay"], restartedSink.MessageIds);
        Assert.NotNull((await ReadStateAsync(database.ConnectionString, "out_replay")).ProcessedAt);
    }

    [Fact]
    public async Task StartedLocalHostRecoversAndProcessesPendingOutbox()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        await InsertOutboxAsync(database.ConnectionString, "out_host_restart", DateTimeOffset.UtcNow.AddMinutes(-1));
        await using var app = await LocalHostApplication.BuildAsync(new LocalHostOptions(
            database.ConnectionString,
            Token,
            outboxPollInterval: TimeSpan.FromMilliseconds(10)));

        await app.StartAsync();
        try
        {
            await WaitUntilProcessedAsync(database.ConnectionString, "out_host_restart", TimeSpan.FromSeconds(2));
            var state = await ReadStateAsync(database.ConnectionString, "out_host_restart");
            Assert.NotNull(state.ProcessedAt);
            Assert.Null(state.FailedAt);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task InsertOutboxAsync(
        string connectionString,
        string id,
        DateTimeOffset availableAt,
        DateTimeOffset? createdAt = null)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            insert into ops_outbox_messages(
                id, aggregate_type, aggregate_id, event_type, event_version, payload,
                created_at, available_at, processed_at, failed_at, attempt_count, last_error)
            values (
                @id, 'run', 'run_test', 'run.test.v1', 1, '{}',
                @created_at, @available_at, null, null, 0, null)
            """;
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@created_at", (createdAt ?? Now).ToString("O"));
        command.Parameters.AddWithValue("@available_at", availableAt.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<OutboxState> ReadStateAsync(string connectionString, string id)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select available_at, processed_at, failed_at, attempt_count, last_error
            from ops_outbox_messages
            where id = @id
            """;
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new OutboxState(
            DateTimeOffset.Parse(reader.GetString(0)),
            reader.IsDBNull(1) ? null : DateTimeOffset.Parse(reader.GetString(1)),
            reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2)),
            reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    private static async Task WaitUntilProcessedAsync(
        string connectionString,
        string id,
        TimeSpan timeout)
    {
        using var timeoutSource = new CancellationTokenSource(timeout);
        while (!timeoutSource.IsCancellationRequested)
        {
            if ((await ReadStateAsync(connectionString, id)).ProcessedAt is not null)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), timeoutSource.Token);
        }

        throw new TimeoutException("The Local Host did not process the pending Outbox message.");
    }

    private sealed record OutboxState(
        DateTimeOffset AvailableAt,
        DateTimeOffset? ProcessedAt,
        DateTimeOffset? FailedAt,
        int AttemptCount,
        string? LastError);

    private sealed class MutableClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
    }

    private sealed class RecordingSink : IOutboxDeliverySink
    {
        public List<string> MessageIds { get; } = [];

        public Task DeliverAsync(OutboxDispatchMessage message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MessageIds.Add(message.Id);
            return Task.CompletedTask;
        }
    }

    private sealed class AlwaysFailingSink(bool retryable) : IOutboxDeliverySink
    {
        public Task DeliverAsync(OutboxDispatchMessage message, CancellationToken cancellationToken) =>
            throw new OutboxDeliveryException("OUTBOX_TEST_FAILURE", retryable);
    }

    private sealed class AcknowledgementCrashRepository(IOutboxRepository inner) : IOutboxRepository
    {
        public Task<OutboxDispatchMessage?> GetNextDueOutboxMessageAsync(
            DateTimeOffset now,
            int maxAttempts,
            CancellationToken cancellationToken) =>
            inner.GetNextDueOutboxMessageAsync(now, maxAttempts, cancellationToken);

        public Task MarkOutboxMessageProcessedAsync(
            string messageId,
            int expectedAttemptCount,
            DateTimeOffset processedAt,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated process interruption before acknowledgement.");

        public Task RecordOutboxMessageFailureAsync(
            string messageId,
            int expectedAttemptCount,
            DateTimeOffset failedAt,
            DateTimeOffset? nextAvailableAt,
            string errorCode,
            CancellationToken cancellationToken) =>
            inner.RecordOutboxMessageFailureAsync(
                messageId,
                expectedAttemptCount,
                failedAt,
                nextAvailableAt,
                errorCode,
                cancellationToken);
    }

    private sealed class TemporaryDatabase : IAsyncDisposable
    {
        private readonly string _directory;

        private TemporaryDatabase(string directory, string connectionString)
        {
            _directory = directory;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<TemporaryDatabase> CreateAsync()
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "ai-orchestration-outbox-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var connectionString = SqliteSchema.CreateConnectionString(Path.Combine(directory, "outbox.db"));
            await SqliteSchema.InitializeAsync(connectionString);
            return new TemporaryDatabase(directory, connectionString);
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }
}
