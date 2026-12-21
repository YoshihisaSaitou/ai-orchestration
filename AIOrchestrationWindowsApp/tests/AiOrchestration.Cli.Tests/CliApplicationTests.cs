using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Api;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Operations;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Cli.Tests;

public sealed class CliApplicationTests
{
    [Fact]
    public void CliReferencesOnlyTheTypedClientAndContractsAtTheLocalApiBoundary()
    {
        var references = typeof(CliApplication).Assembly
            .GetReferencedAssemblies()
            .Select(reference => reference.Name)
            .Where(name => name is not null && name.StartsWith("AiOrchestration.", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("AiOrchestration.Client", references);
        Assert.Contains("AiOrchestration.Contracts", references);
        Assert.DoesNotContain("AiOrchestration.Host", references);
        Assert.DoesNotContain("AiOrchestration.Application", references);
        Assert.DoesNotContain("AiOrchestration.Domain", references);
        Assert.DoesNotContain("AiOrchestration.Infrastructure.Persistence", references);
        Assert.DoesNotContain("AiOrchestration.Desktop", references);
    }

    [Fact]
    public async Task InvalidInputReturnsTwoBeforeEndpointDiscovery()
    {
        var connectionCalls = 0;
        var console = new FakeConsole();
        var application = new CliApplication(
            _ =>
            {
                connectionCalls++;
                throw new InvalidOperationException();
            },
            console);

        var exitCode = await application.RunAsync(
            ["chat", "interactive", "--reasoning", "private"],
            default);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, connectionCalls);
        Assert.Contains("--project is required", console.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MultiTurnChatReconnectsFromCursorAndRefreshesAuthoritativeVersion()
    {
        var console = new FakeConsole("first", "second", "/exit");
        var client = new FakeLocalApiClient { DisconnectFirstStream = true };
        var application = CreateApplication(client, console);

        var exitCode = await application.RunAsync(
            ["chat", "interactive", "--project", "prj_test", "--chat", "cht_test", "--reasoning", "enabled"],
            default);

        Assert.Equal(0, exitCode);
        Assert.Equal([0L, 1L], client.AppendExpectedVersions);
        Assert.Equal("enabled", client.LastReasoningMode);
        Assert.Equal([0L, 1L, 0L], client.StreamCursors);
        Assert.Equal(1, client.StreamCursors.Count(cursor => cursor == 1));
        Assert.Contains("answer", console.OutputText, StringComparison.Ordinal);
        Assert.Equal(2, client.ChatVersion);
    }

    [Fact]
    public async Task JsonModeWritesOnlyVersionedNdjsonRecords()
    {
        var console = new FakeConsole("hello", "/exit");
        var client = new FakeLocalApiClient();
        var application = CreateApplication(client, console);

        var exitCode = await application.RunAsync(
            ["chat", "interactive", "--project", "prj_test", "--chat", "cht_test", "--json", "--no-color"],
            default);

        Assert.Equal(0, exitCode);
        var lines = console.OutputLines.Where(line => line.Length > 0).ToArray();
        Assert.NotEmpty(lines);
        foreach (var line in lines)
        {
            using var document = System.Text.Json.JsonDocument.Parse(line);
            Assert.Equal(1, document.RootElement.GetProperty("schema_version").GetInt32());
            Assert.True(document.RootElement.TryGetProperty("type", out _));
            Assert.DoesNotContain("\u001b", line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FailedRunReturnsExecutionFailureExitCode()
    {
        var console = new FakeConsole("fail");
        var client = new FakeLocalApiClient { FailRun = true };
        var application = CreateApplication(client, console);

        var exitCode = await application.RunAsync(
            ["chat", "interactive", "--project", "prj_test", "--chat", "cht_test"],
            default);

        Assert.Equal(4, exitCode);
        Assert.Contains("RUN_EXECUTION_FAILED", console.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FirstInterruptCancelsCurrentHostRunAndReturnsToPrompt()
    {
        var console = new FakeConsole("cancel this", "/exit");
        var client = new FakeLocalApiClient { WaitForCancellation = true };
        var application = CreateApplication(client, console);
        var execution = application.RunAsync(
            ["chat", "interactive", "--project", "prj_test", "--chat", "cht_test"],
            default);
        await client.StreamStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        console.RaiseCancel();
        var exitCode = await execution.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, exitCode);
        Assert.Equal(1, client.CancelCalls);
        Assert.Contains("Run state: cancelled", console.OutputText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InterruptWhileIdleReturnsOneHundredThirtyWithoutHostMutation()
    {
        var console = new FakeConsole();
        var client = new FakeLocalApiClient();
        var application = CreateApplication(client, console);
        var execution = application.RunAsync(
            ["chat", "interactive", "--project", "prj_test", "--chat", "cht_test"],
            default);
        await console.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        console.RaiseCancel();
        var exitCode = await execution.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(130, exitCode);
        Assert.Equal(0, client.AppendCalls);
        Assert.Equal(0, client.CancelCalls);
    }

    [Fact]
    public async Task DiscoveryAndAuthorizationFailuresUseDocumentedExitCodes()
    {
        var unavailableConsole = new FakeConsole();
        var unavailable = new CliApplication(
            _ => throw new LocalHostDiscoveryException("LOCAL_ENDPOINT_UNAVAILABLE", "Host unavailable."),
            unavailableConsole);
        Assert.Equal(5, await unavailable.RunAsync(
            ["chat", "interactive", "--project", "prj_test"],
            default));
        Assert.Contains("LOCAL_ENDPOINT_UNAVAILABLE", unavailableConsole.ErrorText, StringComparison.Ordinal);

        var deniedConsole = new FakeConsole();
        var deniedClient = new FakeLocalApiClient
        {
            GetChatException = ApiFailure(HttpStatusCode.Forbidden, "PROJECT_ACCESS_DENIED"),
        };
        Assert.Equal(3, await CreateApplication(deniedClient, deniedConsole).RunAsync(
            ["chat", "interactive", "--project", "prj_test", "--chat", "cht_test"],
            default));
    }

    [Fact]
    public async Task LogArgumentsAreValidatedBeforeEndpointDiscovery()
    {
        var connectionCalls = 0;
        var console = new FakeConsole();
        var application = new CliApplication(
            _ =>
            {
                connectionCalls++;
                throw new InvalidOperationException();
            },
            console,
            utcNow: () => new DateTimeOffset(2026, 8, 26, 0, 0, 0, TimeSpan.Zero));

        var exitCode = await application.RunAsync(["logs", "--limit", "201"], default);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, connectionCalls);
        Assert.Contains("--limit", console.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedRelativeLogWindowIsRejectedBeforeEndpointDiscovery()
    {
        var console = new FakeConsole();
        var application = new CliApplication(
            _ => throw new InvalidOperationException(),
            console,
            utcNow: () => new DateTimeOffset(2026, 8, 26, 0, 0, 0, TimeSpan.Zero));

        var exitCode = await application.RunAsync(["logs", "--since", $"{long.MaxValue}d"], default);

        Assert.Equal(2, exitCode);
        Assert.Contains("--since", console.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LogsUsesTypedQueryAndWritesVersionedNdjson()
    {
        var now = new DateTimeOffset(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);
        var console = new FakeConsole();
        var record = new ApplicationLogRecordV1(
            7,
            now.AddMinutes(-5),
            "warning",
            "worker",
            "tool.failed",
            "cor_test",
            "run_test",
            null,
            null,
            null,
            null,
            "Safe failure.",
            "TOOL_FAILED",
            12);
        var client = new FakeLocalApiClient { LogPage = new([record], 7, false) };
        var application = new CliApplication(
            _ => Task.FromResult<ILocalApiClient>(client),
            console,
            (_, _) => Task.CompletedTask,
            () => now);

        var exitCode = await application.RunAsync(
            ["logs", "--level", "warning", "--since", "30m", "--correlation", "cor_test", "--component", "worker", "--limit", "20", "--json"],
            default);

        Assert.Equal(0, exitCode);
        Assert.NotNull(client.LastLogQuery);
        Assert.Equal(now.AddMinutes(-30), client.LastLogQuery.Since);
        Assert.Equal("cor_test", client.LastLogQuery.CorrelationId);
        Assert.Equal("worker", client.LastLogQuery.Component);
        Assert.Equal(20, client.LastLogQuery.Limit);
        using var document = System.Text.Json.JsonDocument.Parse(Assert.Single(console.OutputLines));
        Assert.Equal(1, document.RootElement.GetProperty("schema_version").GetInt32());
        Assert.Equal("log.record", document.RootElement.GetProperty("type").GetString());
        Assert.Equal(7, document.RootElement.GetProperty("data").GetProperty("sequence").GetInt64());
    }

    [Fact]
    public async Task InterruptCancelsLogFollowWithOneHundredThirty()
    {
        var console = new FakeConsole();
        var client = new FakeLocalApiClient { WaitForLogCancellation = true };
        var application = CreateApplication(client, console);
        var execution = application.RunAsync(["logs", "--follow"], default);
        await client.StreamStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        console.RaiseCancel();
        var exitCode = await execution.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(130, exitCode);
        Assert.Contains("Log follow cancelled", console.OutputText, StringComparison.Ordinal);
    }

    private static CliApplication CreateApplication(FakeLocalApiClient client, FakeConsole console) =>
        new(_ => Task.FromResult<ILocalApiClient>(client), console, (_, _) => Task.CompletedTask);

    private static LocalApiException ApiFailure(HttpStatusCode statusCode, string code) =>
        new(statusCode, new ApiErrorV1(code, "Safe failure.", false, "cor_test", new Dictionary<string, object?>()));

    private sealed class FakeConsole : ICliConsole
    {
        private readonly Channel<string?> _input = Channel.CreateUnbounded<string?>();
        private readonly ConcurrentQueue<string> _output = [];
        private readonly ConcurrentQueue<string> _errors = [];

        public FakeConsole(params string[] inputs)
        {
            foreach (var input in inputs)
            {
                _input.Writer.TryWrite(input);
            }
        }

        public event Action? CancelRequested;

        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> OutputLines => [.. _output];

        public string OutputText => string.Concat(_output);

        public string ErrorText => string.Concat(_errors);

        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            ReadStarted.TrySetResult();
            return await _input.Reader.ReadAsync(cancellationToken);
        }

        public void Write(string value) => _output.Enqueue(value);

        public void WriteLine(string value) => _output.Enqueue(value + Environment.NewLine);

        public void WriteErrorLine(string value) => _errors.Enqueue(value + Environment.NewLine);

        public void RaiseCancel() => CancelRequested?.Invoke();
    }

    private sealed class FakeLocalApiClient : ILocalApiClient
    {
        public Task<LocalApiResponse<MessageActionResultV1>> ChangeMessagesAsync(string chatId, long version,
            string messageId, bool fork, string key, CancellationToken token) => throw new NotSupportedException();

        public Task<LocalApiResponse<ChatResponseV1>> RenameChatAsync(string id, long version, string title, CancellationToken token) => throw new NotSupportedException();
        public Task<LocalApiResponse<bool>> MoveChatsAsync(string projectId, MoveChatsRequestV1 request, string key, CancellationToken token) => throw new NotSupportedException();

        public Task<LocalApiResponse<bool>> DeleteChatAsync(string id, long version, CancellationToken token) => throw new NotSupportedException();
        private readonly DateTimeOffset _now = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);
        private int _runNumber;

        public bool DisconnectFirstStream { get; init; }

        public bool WaitForCancellation { get; init; }

        public bool FailRun { get; init; }

        public Exception? GetChatException { get; init; }

        public long ChatVersion { get; private set; }

        public int AppendCalls { get; private set; }

        public int CancelCalls { get; private set; }

        public List<long> AppendExpectedVersions { get; } = [];

        public List<long> StreamCursors { get; } = [];

        public string? LastReasoningMode { get; private set; }

        public TaskCompletionSource StreamStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ApplicationLogPageV1 LogPage { get; set; } = new([], 0, false);

        public ApplicationLogQueryV1? LastLogQuery { get; private set; }

        public List<long> LogStreamCursors { get; } = [];

        public bool WaitForLogCancellation { get; set; }

        public Task<LocalApiResponse<ChatHistoryPageV1>> ListHistoryAsync(string? cursor, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalApiResponse<ChatHistoryPageV1>(new([], null), null, null));

        public Task<LocalApiResponse<ProjectResponseV1>> CreateProjectAsync(
            CreateProjectRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocalApiResponse<ChatResponseV1>> CreateChatAsync(
            string projectId,
            CreateChatRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Response(CreateChat(projectId)));

        public Task<LocalApiResponse<ChatRunContextV1>> GetChatRunContextAsync(string chatId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<LocalApiResponse<ChatResponseV1>> GetChatAsync(
            string chatId,
            CancellationToken cancellationToken = default)
        {
            if (GetChatException is not null)
            {
                throw GetChatException;
            }

            return Task.FromResult(Response(CreateChat("prj_test")));
        }

        public Task<LocalApiResponse<ChatFolderListResponseV1>> ListChatFoldersAsync(
            string projectId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocalApiResponse<ChatFolderResponseV1>> CreateChatFolderAsync(
            string projectId,
            CreateChatFolderRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocalApiResponse<ChatFolderResponseV1>> UpdateChatFolderAsync(
            string folderId,
            long expectedVersion,
            UpdateChatFolderRequestV1 request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocalApiResponse<ChatFolderResponseV1>> DeleteChatFolderAsync(
            string folderId,
            long expectedVersion,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocalApiResponse<ChatResponseV1>> MoveChatAsync(
            string chatId,
            long expectedVersion,
            MoveChatRequestV1 request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocalApiResponse<SystemPromptVersionResponseV1>> AddSystemPromptAsync(
            string chatId,
            long expectedVersion,
            CreateSystemPromptVersionRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocalApiResponse<RunAcceptedResponseV1>> AppendMessageAsync(
            string chatId,
            long expectedVersion,
            AppendMessageRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            AppendCalls++;
            AppendExpectedVersions.Add(expectedVersion);
            LastReasoningMode = request.ReasoningMode;
            ChatVersion++;
            var runNumber = ++_runNumber;
            return Task.FromResult(Response(new RunAcceptedResponseV1(
                $"msg_{runNumber}",
                $"run_{runNumber}",
                "accepted",
                $"/api/v1/runs/run_{runNumber}/events",
                "cbr_test",
                ChatVersion)));
        }

        public Task<LocalApiResponse<RunAcceptedResponseV1>> EditMessageAsync(
            string messageId,
            long expectedVersion,
            EditMessageRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocalApiResponse<RunAcceptedResponseV1>> RegenerateMessageAsync(
            string messageId,
            long expectedVersion,
            string idempotencyKey,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocalApiResponse<RunAcceptedResponseV1>> RegenerateMessageAsync(
            string messageId,
            long expectedVersion,
            RegenerateMessageRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocalApiResponse<RunSnapshotResponseV1>> GetRunAsync(
            string runId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Response(CreateSnapshot(runId, "completed")));

        public Task<LocalApiResponse<RunSnapshotResponseV1>> CancelRunAsync(
            string runId,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            CancelCalls++;
            return Task.FromResult(Response(CreateSnapshot(runId, "cancelled")));
        }

        public async IAsyncEnumerable<RunEventV1> WatchRunEventsAsync(
            string runId,
            long afterSequence = 0,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamCursors.Add(afterSequence);
            StreamStarted.TrySetResult();
            if (WaitForCancellation)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                yield break;
            }

            if (DisconnectFirstStream && runId == "run_1" && afterSequence == 0)
            {
                yield return new RunEventV1(1, "run.accepted.v1", "{\"phase\":\"accepted\"}");
                throw new HttpRequestException("simulated disconnect");
            }

            if (afterSequence <= 1)
            {
                yield return new RunEventV1(1, "run.accepted.v1", "{\"phase\":\"accepted\"}");
            }

            if (FailRun)
            {
                yield return new RunEventV1(2, "run.failed.v1", "{\"phase\":\"failed\"}");
                yield break;
            }

            yield return new RunEventV1(2, "agent.output.delta.v1", "{\"delta\":\"answer\"}");
            yield return new RunEventV1(3, "run.completed.v1", "{\"phase\":\"completed\"}");
        }

        public Task<LocalApiResponse<ApplicationLogPageV1>> QueryLogsAsync(
            ApplicationLogQueryV1 query,
            CancellationToken cancellationToken = default)
        {
            LastLogQuery = query;
            return Task.FromResult(Response(LogPage));
        }

        public async IAsyncEnumerable<ApplicationLogRecordV1> WatchLogEventsAsync(
            ApplicationLogQueryV1 query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LogStreamCursors.Add(query.AfterSequence);
            StreamStarted.TrySetResult();
            if (WaitForLogCancellation)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            yield break;
        }

        private ChatResponseV1 CreateChat(string projectId) => new(
            "cht_test",
            projectId,
            "CLI Chat",
            "cbr_test",
            null,
            ChatVersion,
            _now,
            [new ChatBranchResponseV1("cbr_test", null, null, "initial", _now)],
            [],
            []);

        private RunSnapshotResponseV1 CreateSnapshot(string runId, string state) => new(
            runId,
            "prj_test",
            "cht_test",
            "cbr_test",
            "msg_test",
            null,
            "model_default",
            "balanced",
            state,
            state == "cancelled" ? "cancelled_by_user" : null,
            _now,
            _now,
            state is "completed" or "cancelled" ? 1 : 0);

        private static LocalApiResponse<T> Response<T>(T value) => new(value, null, "cor_test");
    }
}
