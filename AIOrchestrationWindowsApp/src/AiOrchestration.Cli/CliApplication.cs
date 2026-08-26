using System.Net;
using System.Text.Json;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Operations;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Cli;

internal enum CliExitCode
{
    Success = 0,
    InvalidInput = 2,
    PermissionDenied = 3,
    ExecutionFailed = 4,
    ConnectionFailed = 5,
    Cancelled = 130,
}

internal sealed class CliApplication(
    Func<CancellationToken, Task<ILocalApiClient>> connectionFactory,
    ICliConsole console,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<DateTimeOffset>? utcNow = null)
{
    private const int MaxReconnectAttempts = 3;
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromMilliseconds(250);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    private readonly object _interruptLock = new();
    private CancellationTokenSource? _readCancellation;
    private CancellationTokenSource? _streamCancellation;
    private string? _activeRunId;
    private bool _cancelCurrentRun;
    private bool _terminate;

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = CliCommandLine.Parse(args, _utcNow());
        if (parsed.ShowHelp)
        {
            console.WriteLine(CliCommandLine.Usage);
            return (int)CliExitCode.Success;
        }

        if (!parsed.IsSuccess)
        {
            console.WriteErrorLine(parsed.Error ?? "Invalid command input.");
            console.WriteErrorLine(CliCommandLine.Usage);
            return (int)CliExitCode.InvalidInput;
        }

        var options = parsed.Options!;
        var output = new CliOutput(console, options.Json);
        ILocalApiClient client;
        try
        {
            client = await connectionFactory(cancellationToken);
        }
        catch (Exception exception)
        {
            return WriteFailure(output, exception);
        }

        console.CancelRequested += OnCancelRequested;
        try
        {
            return options switch
            {
                InteractiveChatOptions chat => await RunInteractiveAsync(client, chat, output, cancellationToken),
                LogOptions logs => await RunLogsAsync(client, logs, output, cancellationToken),
                _ => throw new InvalidOperationException("The parsed CLI command is unsupported."),
            };
        }
        finally
        {
            console.CancelRequested -= OnCancelRequested;
            _readCancellation?.Dispose();
            _streamCancellation?.Dispose();
        }
    }

    private async Task<int> RunLogsAsync(
        ILocalApiClient client,
        LogOptions options,
        CliOutput output,
        CancellationToken cancellationToken)
    {
        var query = new ApplicationLogQueryV1(
            options.Level,
            options.Since,
            options.CorrelationId,
            options.Component,
            0,
            options.Limit);
        long cursor;
        try
        {
            var page = (await client.QueryLogsAsync(query, cancellationToken)).Value;
            foreach (var record in page.Items)
            {
                output.LogRecord(record);
            }

            cursor = page.NextSequence;
        }
        catch (Exception exception)
        {
            return WriteFailure(output, exception);
        }

        if (!options.Follow)
        {
            return (int)CliExitCode.Success;
        }

        var reconnectAttempt = 0;
        using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_interruptLock)
        {
            _streamCancellation = streamCancellation;
        }

        try
        {
            while (true)
            {
                try
                {
                    var followQuery = query with { AfterSequence = cursor, Limit = 200 };
                    await foreach (var record in client.WatchLogEventsAsync(followQuery, streamCancellation.Token))
                    {
                        if (record.Sequence <= cursor)
                        {
                            continue;
                        }

                        cursor = record.Sequence;
                        output.LogRecord(record);
                        reconnectAttempt = 0;
                    }

                    throw new HttpRequestException("The log event stream ended unexpectedly.");
                }
                catch (OperationCanceledException) when (streamCancellation.IsCancellationRequested)
                {
                    output.Cancelled(null, "Log follow cancelled.");
                    return (int)CliExitCode.Cancelled;
                }
                catch (Exception exception) when (IsRetryableStreamFailure(exception))
                {
                    reconnectAttempt++;
                    if (reconnectAttempt > MaxReconnectAttempts)
                    {
                        output.Error(
                            "CLI_LOG_RECONNECT_EXHAUSTED",
                            $"Log follow could not be resumed after sequence {cursor}.",
                            CliExitCode.ConnectionFailed);
                        return (int)CliExitCode.ConnectionFailed;
                    }

                    await _delay(ReconnectDelay * reconnectAttempt, streamCancellation.Token);
                }
                catch (Exception exception)
                {
                    return WriteFailure(output, exception);
                }
            }
        }
        finally
        {
            lock (_interruptLock)
            {
                _streamCancellation = null;
            }
        }
    }

    private async Task<int> RunInteractiveAsync(
        ILocalApiClient client,
        InteractiveChatOptions options,
        CliOutput output,
        CancellationToken cancellationToken)
    {
        ChatResponseV1 chat;
        try
        {
            if (options.ChatId is null)
            {
                chat = (await client.CreateChatAsync(
                    options.ProjectId,
                    new CreateChatRequestV1("CLI Chat"),
                    NewIdempotencyKey(),
                    cancellationToken)).Value;
            }
            else
            {
                chat = (await client.GetChatAsync(options.ChatId, cancellationToken)).Value;
                if (!string.Equals(chat.ProjectId, options.ProjectId, StringComparison.Ordinal))
                {
                    output.Error(
                        "CLI_CHAT_PROJECT_MISMATCH",
                        "The requested Chat does not belong to the requested Project.",
                        CliExitCode.InvalidInput);
                    return (int)CliExitCode.InvalidInput;
                }
            }
        }
        catch (Exception exception)
        {
            return WriteFailure(output, exception);
        }

        output.SessionStarted(chat.Id, chat.ProjectId, chat.Version, options.ReasoningMode);
        while (true)
        {
            if (IsTerminationRequested())
            {
                output.Cancelled(null, "CLI session cancelled.");
                return (int)CliExitCode.Cancelled;
            }

            if (!options.Json)
            {
                console.Write("> ");
            }

            string? input;
            using (var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                lock (_interruptLock)
                {
                    _readCancellation = readCancellation;
                }

                try
                {
                    input = await console.ReadLineAsync(readCancellation.Token);
                }
                catch (OperationCanceledException) when (readCancellation.IsCancellationRequested)
                {
                    output.Cancelled(null, "CLI session cancelled.");
                    return (int)CliExitCode.Cancelled;
                }
                finally
                {
                    lock (_interruptLock)
                    {
                        if (ReferenceEquals(_readCancellation, readCancellation))
                        {
                            _readCancellation = null;
                        }
                    }
                }
            }

            if (input is null || input.Trim() is "/exit" or "exit")
            {
                output.SessionEnded(chat.Id);
                return (int)CliExitCode.Success;
            }

            var prompt = input.Trim();
            if (prompt.Length == 0)
            {
                continue;
            }

            RunAcceptedResponseV1 accepted;
            try
            {
                accepted = (await client.AppendMessageAsync(
                    chat.Id,
                    chat.Version,
                    new AppendMessageRequestV1("user", prompt, "internal", [])
                    {
                        ReasoningMode = options.ReasoningMode,
                        ExecutionProfile = "balanced",
                        ClientRequestId = $"cli_{Guid.CreateVersion7():N}",
                    },
                    NewIdempotencyKey(),
                    cancellationToken)).Value;
                chat = chat with { Version = accepted.ChatVersion, ActiveBranchId = accepted.BranchId };
            }
            catch (Exception exception)
            {
                return WriteFailure(output, exception);
            }

            output.RunAccepted(accepted);
            var streamResult = await StreamRunAsync(client, accepted.RunId, output, cancellationToken);
            if (streamResult.ExitCode is not null)
            {
                return (int)streamResult.ExitCode.Value;
            }

            if (streamResult.Interrupted)
            {
                try
                {
                    var cancelled = await client.CancelRunAsync(accepted.RunId, NewIdempotencyKey(), CancellationToken.None);
                    output.Cancelled(accepted.RunId, $"Run state: {cancelled.Value.State}");
                }
                catch (Exception exception)
                {
                    return WriteFailure(output, exception);
                }

                if (IsTerminationRequested())
                {
                    return (int)CliExitCode.Cancelled;
                }
            }

            try
            {
                chat = (await client.GetChatAsync(chat.Id, cancellationToken)).Value;
            }
            catch (Exception exception)
            {
                return WriteFailure(output, exception);
            }
        }
    }

    private async Task<StreamResult> StreamRunAsync(
        ILocalApiClient client,
        string runId,
        CliOutput output,
        CancellationToken cancellationToken)
    {
        long cursor = 0;
        var reconnectAttempt = 0;
        using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_interruptLock)
        {
            _activeRunId = runId;
            _streamCancellation = streamCancellation;
            _cancelCurrentRun = false;
        }

        try
        {
            while (true)
            {
                try
                {
                    await foreach (var runEvent in client.WatchRunEventsAsync(runId, cursor, streamCancellation.Token))
                    {
                        if (runEvent.Sequence <= cursor)
                        {
                            continue;
                        }

                        cursor = runEvent.Sequence;
                        output.RunEvent(runId, runEvent);
                        reconnectAttempt = 0;
                        if (IsTerminalEvent(runEvent.EventType))
                        {
                            if (string.Equals(runEvent.EventType, "run.failed.v1", StringComparison.Ordinal))
                            {
                                output.Error(
                                    "RUN_EXECUTION_FAILED",
                                    $"Run {runId} failed. Inspect the redacted Host log with its correlation ID for details.",
                                    CliExitCode.ExecutionFailed);
                                return new StreamResult(false, CliExitCode.ExecutionFailed);
                            }

                            return StreamResult.Completed;
                        }
                    }

                    var snapshot = await client.GetRunAsync(runId, streamCancellation.Token);
                    if (IsTerminalState(snapshot.Value.State))
                    {
                        output.RunTerminalSnapshot(snapshot.Value);
                        if (string.Equals(snapshot.Value.State, "failed", StringComparison.Ordinal))
                        {
                            output.Error(
                                "RUN_EXECUTION_FAILED",
                                $"Run {runId} failed. Inspect the redacted Host log with its correlation ID for details.",
                                CliExitCode.ExecutionFailed);
                            return new StreamResult(false, CliExitCode.ExecutionFailed);
                        }

                        return StreamResult.Completed;
                    }

                    throw new HttpRequestException("The Run event stream ended before a terminal event.");
                }
                catch (OperationCanceledException) when (streamCancellation.IsCancellationRequested && IsRunCancellationRequested())
                {
                    return StreamResult.CancelCurrentRun;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new StreamResult(false, CliExitCode.Cancelled);
                }
                catch (Exception exception) when (IsRetryableStreamFailure(exception))
                {
                    reconnectAttempt++;
                    if (reconnectAttempt > MaxReconnectAttempts)
                    {
                        output.Error(
                            "CLI_STREAM_RECONNECT_EXHAUSTED",
                            $"Run progress could not be resumed after sequence {cursor}; the durable Host Run was not deleted.",
                            CliExitCode.ConnectionFailed);
                        return new StreamResult(false, CliExitCode.ConnectionFailed);
                    }

                    await _delay(ReconnectDelay * reconnectAttempt, streamCancellation.Token);
                }
                catch (Exception exception)
                {
                    var failure = MapFailure(exception);
                    output.Error(failure.Code, failure.Message, failure.ExitCode);
                    return new StreamResult(false, failure.ExitCode);
                }
            }
        }
        finally
        {
            lock (_interruptLock)
            {
                _activeRunId = null;
                _streamCancellation = null;
                _cancelCurrentRun = false;
            }
        }
    }

    private void OnCancelRequested()
    {
        lock (_interruptLock)
        {
            if (_activeRunId is not null)
            {
                if (_cancelCurrentRun)
                {
                    _terminate = true;
                }

                _cancelCurrentRun = true;
                _streamCancellation?.Cancel();
                return;
            }

            _terminate = true;
            _readCancellation?.Cancel();
            _streamCancellation?.Cancel();
        }
    }

    private bool IsRunCancellationRequested()
    {
        lock (_interruptLock)
        {
            return _cancelCurrentRun;
        }
    }

    private bool IsTerminationRequested()
    {
        lock (_interruptLock)
        {
            return _terminate;
        }
    }

    private int WriteFailure(CliOutput output, Exception exception)
    {
        var failure = MapFailure(exception);
        output.Error(failure.Code, failure.Message, failure.ExitCode);
        return (int)failure.ExitCode;
    }

    private static FailureResult MapFailure(Exception exception) => exception switch
    {
        LocalHostDiscoveryException item => new FailureResult(item.Code, item.Message, CliExitCode.ConnectionFailed),
        HttpRequestException => new FailureResult("LOCAL_HOST_UNAVAILABLE", "The Local Host connection failed.", CliExitCode.ConnectionFailed),
        OperationCanceledException => new FailureResult("CLI_CANCELLED", "The CLI operation was cancelled.", CliExitCode.Cancelled),
        LocalApiException item when item.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            new FailureResult(item.Error.Code, item.Error.Message, CliExitCode.PermissionDenied),
        LocalApiException item when item.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity =>
            new FailureResult(item.Error.Code, item.Error.Message, CliExitCode.InvalidInput),
        LocalApiException item when item.Error.Retryable =>
            new FailureResult(item.Error.Code, item.Error.Message, CliExitCode.ConnectionFailed),
        LocalApiException item => new FailureResult(item.Error.Code, item.Error.Message, CliExitCode.ExecutionFailed),
        _ => new FailureResult("CLI_EXECUTION_FAILED", "The CLI operation failed.", CliExitCode.ExecutionFailed),
    };

    private static bool IsRetryableStreamFailure(Exception exception) => exception switch
    {
        HttpRequestException => true,
        IOException => true,
        LocalApiException item => item.Error.Retryable,
        _ => false,
    };

    private static bool IsTerminalEvent(string eventType) =>
        eventType is "run.completed.v1" or "run.failed.v1" or "run.cancelled.v1";

    private static bool IsTerminalState(string state) =>
        state is "completed" or "failed" or "cancelled";

    private static string NewIdempotencyKey() => $"cli-{Guid.CreateVersion7():N}";

    private sealed record FailureResult(string Code, string Message, CliExitCode ExitCode);

    private sealed record StreamResult(bool Interrupted, CliExitCode? ExitCode)
    {
        public static StreamResult Completed { get; } = new(false, null);

        public static StreamResult CancelCurrentRun { get; } = new(true, null);
    }
}

internal sealed class CliOutput(ICliConsole console, bool json)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public void SessionStarted(string chatId, string projectId, long chatVersion, string reasoningMode) =>
        Write(
            "session.started",
            new { chat_id = chatId, project_id = projectId, chat_version = chatVersion, reasoning_mode = reasoningMode },
            $"Chat {chatId} に接続しました（version {chatVersion}, reasoning {reasoningMode}）。");

    public void SessionEnded(string chatId) =>
        Write("session.ended", new { chat_id = chatId }, "CLI Chatを終了しました。");

    public void RunAccepted(RunAcceptedResponseV1 accepted) =>
        Write(
            "run.accepted",
            new { run_id = accepted.RunId, chat_version = accepted.ChatVersion, branch_id = accepted.BranchId },
            $"Run {accepted.RunId} を受け付けました。");

    public void RunEvent(string runId, RunEventV1 runEvent)
    {
        if (json)
        {
            WriteJson("run.event", new
            {
                run_id = runId,
                sequence = runEvent.Sequence,
                event_type = runEvent.EventType,
                data = ParseJson(runEvent.Data),
            });
            return;
        }

        if (string.Equals(runEvent.EventType, "agent.output.delta.v1", StringComparison.Ordinal))
        {
            console.Write(ReadPublicDelta(runEvent.Data));
            return;
        }

        console.WriteLine($"[{runEvent.Sequence}] {runEvent.EventType}");
    }

    public void RunTerminalSnapshot(RunSnapshotResponseV1 snapshot) =>
        Write(
            "run.terminal",
            new { run_id = snapshot.RunId, state = snapshot.State, version = snapshot.Version },
            $"Run {snapshot.RunId}: {snapshot.State}");

    public void LogRecord(ApplicationLogRecordV1 record) =>
        Write(
            "log.record",
            record,
            $"{record.Timestamp:O} [{record.Level}] {record.Component} {record.EventId}: {record.Message}"
                + (record.CorrelationId is null ? string.Empty : $" correlation={record.CorrelationId}"));

    public void Cancelled(string? runId, string message) =>
        Write("cancelled", new { run_id = runId, message }, message);

    public void Error(string code, string message, CliExitCode exitCode)
    {
        if (json)
        {
            WriteJson("error", new { code, message, exit_code = (int)exitCode });
        }
        else
        {
            console.WriteErrorLine($"{code}: {message}");
        }
    }

    private void Write(string eventType, object data, string text)
    {
        if (json)
        {
            WriteJson(eventType, data);
        }
        else
        {
            console.WriteLine(text);
        }
    }

    private void WriteJson(string eventType, object data) =>
        console.WriteLine(JsonSerializer.Serialize(
            new { schema_version = 1, type = eventType, data },
            JsonOptions));

    private static object ParseJson(string value)
    {
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(value, JsonOptions);
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private static string ReadPublicDelta(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("delta", out var delta))
            {
                return delta.GetString() ?? string.Empty;
            }

            if (document.RootElement.TryGetProperty("content", out var content))
            {
                return content.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
        }

        return string.Empty;
    }
}
