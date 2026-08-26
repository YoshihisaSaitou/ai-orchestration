using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Runs;

public sealed class TaskAttemptService(
    ITaskAttemptRepository repository,
    IRunRepository runRepository,
    IClock clock,
    IEntityIdGenerator idGenerator)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<WorkerTaskAcquireResponseV1> AcquireAsync(
        string workItemId,
        WorkerTaskAcquireRequestV1 request,
        CancellationToken cancellationToken)
    {
        ValidateIdentity(workItemId, request.WorkerId, request.RunId);
        ArgumentOutOfRangeException.ThrowIfNegative(request.ExpectedRunVersion);
        var now = clock.UtcNow;
        var snapshot = await repository.GetAcquisitionSnapshotAsync(
            workItemId,
            request.WorkerId,
            request.RunId,
            now,
            cancellationToken);
        EnsureExecutingVersion(snapshot.Run, request.ExpectedRunVersion);

        if (snapshot.RunningAttempt is not null)
        {
            var runningTask = snapshot.RunningTask
                ?? throw new TaskAttemptConflictException("The running Task Attempt has no matching Task.");
            var runningAttempt = snapshot.RunningAttempt;
            if (!string.Equals(runningAttempt.LeaseOwner, request.WorkerId, StringComparison.Ordinal))
            {
                if (runningAttempt.LeaseExpiresAt > now)
                {
                    throw new TaskAttemptConflictException("The running Task Attempt is owned by another Worker.");
                }

                runningAttempt = await repository.ReassignTaskAttemptAsync(
                    workItemId,
                    request.WorkerId,
                    request.RunId,
                    runningAttempt.Id,
                    runningAttempt.Version,
                    now,
                    cancellationToken);
            }

            return Map(snapshot.Run, runningTask, runningAttempt);
        }

        if (snapshot.NextReadyTask is null)
        {
            return new WorkerTaskAcquireResponseV1("executing", snapshot.Run.Version, null);
        }

        var ready = snapshot.NextReadyTask;
        var task = ready with
        {
            State = "running",
            AttemptCount = ready.AttemptCount + 1,
            UpdatedAt = now,
            Version = ready.Version + 1,
        };
        var attempt = new TaskAttemptData(
            idGenerator.NewId("atm"),
            workItemId,
            task.Id,
            task.RunId,
            task.ProjectId,
            task.AttemptCount,
            "running",
            request.WorkerId,
            snapshot.WorkLeaseExpiresAt,
            null,
            null,
            null,
            null,
            null,
            now,
            null,
            now,
            now,
            0);
        var payload = CreateStatePayload(task, attempt, "running", now);
        var runEvent = new RunEventRecord(
            idGenerator.NewId("evt"),
            task.RunId,
            0,
            "task.state.changed.v1",
            1,
            payload,
            "public",
            now);
        var outbox = new OutboxMessage(
            idGenerator.NewId("obx"),
            "run",
            task.RunId,
            runEvent.EventType,
            runEvent.EventVersion,
            payload,
            now,
            now);
        try
        {
            await repository.AcquireTaskAttemptAsync(
                workItemId,
                request.WorkerId,
                now,
                new TaskAttemptAcquireCommit(
                    request.ExpectedRunVersion,
                    task,
                    ready.Version,
                    attempt,
                    runEvent,
                    outbox),
                cancellationToken);
        }
        catch (TaskAttemptConflictException)
        {
            var replay = await repository.GetAcquisitionSnapshotAsync(
                workItemId,
                request.WorkerId,
                request.RunId,
                now,
                cancellationToken);
            if (replay.RunningAttempt is not null && replay.RunningTask is not null)
            {
                return Map(replay.Run, replay.RunningTask, replay.RunningAttempt);
            }

            throw;
        }

        return Map(snapshot.Run, task, attempt);
    }

    public async Task<WorkerTaskCompleteResponseV1> CompleteAsync(
        string workItemId,
        string attemptId,
        WorkerTaskCompleteRequestV1 request,
        CancellationToken cancellationToken)
    {
        ValidateIdentity(workItemId, request.WorkerId, request.RunId);
        if (string.IsNullOrWhiteSpace(attemptId) || string.IsNullOrWhiteSpace(request.TaskId))
        {
            throw new ArgumentException("attempt_id and task_id are required.", nameof(request));
        }
        ArgumentOutOfRangeException.ThrowIfNegative(request.ExpectedRunVersion);
        ArgumentOutOfRangeException.ThrowIfNegative(request.ExpectedTaskVersion);
        var now = clock.UtcNow;
        await runRepository.ValidateRunWorkLeaseAsync(
            workItemId,
            request.WorkerId,
            request.RunId,
            now,
            cancellationToken);
        var result = Canonicalize(request);
        var completionHash = Hash(result);
        var snapshot = await repository.GetCompletionSnapshotAsync(attemptId, cancellationToken)
            ?? throw new ResourceNotFoundException("TASK_ATTEMPT_NOT_FOUND", "The Task Attempt was not found.");
        ValidateCompletionScope(snapshot, request, attemptId);
        EnsureExecutingVersion(snapshot.Run, request.ExpectedRunVersion);

        if (snapshot.Attempt.State != "running")
        {
            if ((request.ExpectedTaskVersion == snapshot.Task.Version
                    || request.ExpectedTaskVersion == snapshot.Task.Version - 1)
                && string.Equals(snapshot.Attempt.CompletionHash, completionHash, StringComparison.Ordinal)
                && snapshot.Attempt.CompletionResponseJson is not null)
            {
                return JsonSerializer.Deserialize<WorkerTaskCompleteResponseV1>(
                    snapshot.Attempt.CompletionResponseJson,
                    JsonOptions) ?? throw new TaskAttemptConflictException("The persisted completion response is invalid.");
            }

            throw new TaskAttemptConflictException("The terminal Task Attempt does not match the replay request.");
        }

        if (snapshot.Task.Version != request.ExpectedTaskVersion)
        {
            throw new TaskAttemptConflictException("The Task changed before completion.");
        }

        var succeeded = result.Outcome == "succeeded";
        var taskState = succeeded
            ? "succeeded"
            : snapshot.Task.AttemptCount < snapshot.Task.MaxAttempts ? "ready" : "failed";
        var task = snapshot.Task with
        {
            State = taskState,
            UpdatedAt = now,
            Version = snapshot.Task.Version + 1,
        };
        var newlyReady = succeeded
            ? snapshot.DependentsReadyOnSuccess.Select(item => item with
            {
                State = "ready",
                UpdatedAt = now,
                Version = item.Version + 1,
            }).ToArray()
            : [];
        var response = new WorkerTaskCompleteResponseV1(
            attemptId,
            snapshot.Attempt.AttemptNumber,
            result.Outcome,
            task.Id,
            task.State,
            task.Version,
            completionHash,
            newlyReady.Select(item => item.Id).ToArray());
        var responseJson = JsonSerializer.Serialize(response, JsonOptions);
        var attempt = snapshot.Attempt with
        {
            State = result.Outcome,
            LeaseOwner = null,
            LeaseExpiresAt = null,
            CompletionSchemaVersion = result.ResultSchemaVersion,
            CompletionHash = completionHash,
            CompletionResponseJson = responseJson,
            ResultCode = result.ResultCode,
            ErrorCode = result.ErrorCode,
            FinishedAt = now,
            UpdatedAt = now,
            Version = snapshot.Attempt.Version + 1,
        };
        var changedTasks = new[] { task }.Concat(newlyReady).ToArray();
        var events = changedTasks.Select(item => new RunEventRecord(
            idGenerator.NewId("evt"),
            item.RunId,
            0,
            "task.state.changed.v1",
            1,
            CreateStatePayload(item, item.Id == task.Id ? attempt : null, item.State, now),
            "public",
            now)).ToArray();
        var outbox = events.Select(item => new OutboxMessage(
            idGenerator.NewId("obx"),
            "run",
            item.RunId,
            item.EventType,
            item.EventVersion,
            item.PayloadJson,
            now,
            now)).ToArray();
        try
        {
            await repository.CompleteTaskAttemptAsync(
                workItemId,
                request.WorkerId,
                now,
                new TaskAttemptCompleteCommit(
                    request.ExpectedRunVersion,
                    task,
                    snapshot.Task.Version,
                    attempt,
                    snapshot.Attempt.Version,
                    newlyReady,
                    events,
                    outbox),
                cancellationToken);
        }
        catch (TaskAttemptConflictException)
        {
            var replay = await repository.GetCompletionSnapshotAsync(attemptId, cancellationToken);
            if (replay?.Attempt.CompletionHash == completionHash
                && replay.Attempt.CompletionResponseJson is not null)
            {
                return JsonSerializer.Deserialize<WorkerTaskCompleteResponseV1>(
                    replay.Attempt.CompletionResponseJson,
                    JsonOptions) ?? throw new TaskAttemptConflictException("The persisted completion response is invalid.");
            }

            throw;
        }

        return response;
    }

    private static CanonicalTaskResultV1 Canonicalize(WorkerTaskCompleteRequestV1 request)
    {
        if (request.ResultSchemaVersion != "task-result-v1"
            || request.Outcome is not ("succeeded" or "failed"))
        {
            throw new TaskResultSchemaException("The Task result schema or outcome is invalid.");
        }
        if (request.Outcome == "succeeded")
        {
            if (request.ErrorCode is not null || (request.ResultCode is not null && !IsCode(request.ResultCode)))
            {
                throw new TaskResultSchemaException("A successful Task result may contain only a valid result_code.");
            }
        }
        else if (request.ResultCode is not null || request.ErrorCode is null || !IsCode(request.ErrorCode))
        {
            throw new TaskResultSchemaException("A failed Task result requires one valid error_code and no result_code.");
        }

        return new CanonicalTaskResultV1(
            request.ResultSchemaVersion,
            request.Outcome,
            request.ResultCode,
            request.ErrorCode);
    }

    private static bool IsCode(string value) => value.Length is >= 1 and <= 100
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static string Hash(CanonicalTaskResultV1 result)
    {
        var json = JsonSerializer.Serialize(result, JsonOptions);
        return $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant()}";
    }

    private static void ValidateCompletionScope(
        TaskAttemptCompletionSnapshot snapshot,
        WorkerTaskCompleteRequestV1 request,
        string attemptId)
    {
        if (snapshot.Attempt.Id != attemptId
            || snapshot.Attempt.RunId != request.RunId
            || snapshot.Attempt.TaskId != request.TaskId
            || snapshot.Task.Id != request.TaskId)
        {
            throw new TaskAttemptConflictException("The Task Attempt scope does not match the request.");
        }
    }

    private static void EnsureExecutingVersion(RunExecution run, long expectedVersion)
    {
        if (run.State != RunState.Executing || run.Version != expectedVersion)
        {
            throw new RunTransitionConflictException("The Run cannot execute a Task from its current state or version.");
        }
    }

    private static void ValidateIdentity(string workItemId, string workerId, string runId)
    {
        if (string.IsNullOrWhiteSpace(workItemId) || workItemId.Length > 40
            || string.IsNullOrWhiteSpace(runId) || runId.Length > 40
            || string.IsNullOrEmpty(workerId) || workerId.Length > 100
            || workerId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
        {
            throw new ArgumentException("The Worker Task identity is invalid.");
        }
    }

    private static WorkerTaskAcquireResponseV1 Map(
        RunExecution run,
        PlanTaskData task,
        TaskAttemptData attempt) => new(
        "executing",
        run.Version,
        new WorkerTaskAttemptV1(
            attempt.Id,
            task.Id,
            task.TaskKey,
            attempt.AttemptNumber,
            task.State,
            task.Version,
            attempt.LeaseExpiresAt ?? throw new TaskAttemptConflictException("The running Attempt has no Lease.")));

    private static string CreateStatePayload(
        PlanTaskData task,
        TaskAttemptData? attempt,
        string state,
        DateTimeOffset now) => JsonSerializer.Serialize(
        new TaskStateChangedEventV1(
            task.RunId,
            task.Id,
            task.TaskKey,
            state,
            attempt?.Id,
            attempt?.AttemptNumber,
            now),
        JsonOptions);

    private sealed record CanonicalTaskResultV1(
        [property: JsonPropertyName("result_schema_version")] string ResultSchemaVersion,
        [property: JsonPropertyName("outcome")] string Outcome,
        [property: JsonPropertyName("result_code")] string? ResultCode,
        [property: JsonPropertyName("error_code")] string? ErrorCode);

    private sealed record TaskStateChangedEventV1(
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("task_id")] string TaskId,
        [property: JsonPropertyName("task_key")] string TaskKey,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("attempt_id")] string? AttemptId,
        [property: JsonPropertyName("attempt_number")] int? AttemptNumber,
        [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt);
}

public sealed class TaskResultSchemaException(string message) : Exception(message);
