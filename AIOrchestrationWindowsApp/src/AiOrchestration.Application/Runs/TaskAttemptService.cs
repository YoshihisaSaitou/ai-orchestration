using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Models;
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
        var completionHash = result.CompletionHash;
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
            newlyReady.Select(item => item.Id).ToArray(),
            result.PublicOutputHash,
            request.FailedRole,
            request.GenerationModel);
        var responseJson = JsonSerializer.Serialize(response, JsonOptions);
        var attempt = snapshot.Attempt with
        {
            State = result.Outcome,
            LeaseOwner = null,
            LeaseExpiresAt = null,
            CompletionSchemaVersion = request.ResultSchemaVersion,
            CompletionHash = completionHash,
            CompletionResponseJson = responseJson,
            ResultCode = result.ResultCode,
            ErrorCode = result.ErrorCode,
            RuntimeModelId = result.RuntimeModelId,
            PromptTemplateVersion = result.PromptTemplateVersion,
            PublicOutput = result.PublicOutput,
            PublicOutputHash = result.PublicOutputHash,
            UsageJson = result.Usage is null ? null : JsonSerializer.Serialize(result.Usage, JsonOptions),
            FinishReason = result.FinishReason,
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
                    outbox,
                    request.FailedRole),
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

    private static CanonicalTaskResult Canonicalize(WorkerTaskCompleteRequestV1 request)
    {
        if (request.Outcome is not ("succeeded" or "failed"))
        {
            throw new TaskResultSchemaException("The Task result schema or outcome is invalid.");
        }

        if (request.GenerationModel is { } model && (request.FailedRole == null
            || (model.FileName != null && !GenerationModelV1.ValidFileName(model.FileName))))
            throw new TaskResultSchemaException("Invalid model for failed generation.");

        if (request.FailedRole is { } role && (request.Outcome != "failed"
            || request.ResultSchemaVersion != "task-generation-result-v1"
            || (role != "worker" && !UserAgentV1.ValidId(role))))
        {
            throw new TaskResultSchemaException("Invalid failed role for this result.");
        }

        if (request.ResultSchemaVersion == "task-result-v1")
        {
            return CanonicalizeLegacy(request);
        }

        if (request.ResultSchemaVersion != "task-generation-result-v1")
        {
            throw new TaskResultSchemaException("The Task result schema or outcome is invalid.");
        }

        return CanonicalizeGeneration(request);
    }

    private static CanonicalTaskResult CanonicalizeLegacy(WorkerTaskCompleteRequestV1 request)
    {
        if (request.RuntimeModelId is not null
            || request.PromptTemplateVersion is not null
            || request.PublicOutput is not null
            || request.FinishReason is not null
            || request.Usage is not null)
        {
            throw new TaskResultSchemaException("task-result-v1 does not accept generation fields.");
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

        var legacy = new CanonicalTaskResultV1(
            request.ResultSchemaVersion,
            request.Outcome,
            request.ResultCode,
            request.ErrorCode);
        return new CanonicalTaskResult(
            request.Outcome,
            request.ResultCode,
            request.ErrorCode,
            null,
            null,
            null,
            null,
            null,
            null,
            Hash(legacy));
    }

    private static CanonicalTaskResult CanonicalizeGeneration(WorkerTaskCompleteRequestV1 request)
    {
        if (!IsModelId(request.RuntimeModelId)
            || request.PromptTemplateVersion != "worker-task-text-v1")
        {
            throw new TaskResultSchemaException("The generation Model or Prompt Template identity is invalid.");
        }

        if (request.Outcome == "succeeded")
        {
            if (request.ResultCode != "MODEL_GENERATION_COMPLETED"
                || request.ErrorCode is not null
                || request.PublicOutput is null
                || request.PublicOutput.Length is < 1 or > 32768
                || string.IsNullOrWhiteSpace(request.PublicOutput)
                || !IsCode(request.FinishReason)
                || (request.Usage is not null && !IsValidUsage(request.Usage)))
            {
                throw new TaskResultSchemaException("The successful generation result is invalid.");
            }
        }
        else if (request.ResultCode is not null
            || request.ErrorCode is null
            || !IsCode(request.ErrorCode)
            || request.PublicOutput is not null
            || request.FinishReason is not null
            || request.Usage is not null)
        {
            throw new TaskResultSchemaException("The failed generation result is invalid.");
        }

        var usage = request.Usage is null
            ? null
            : new CanonicalTaskUsageV1(
                request.Usage.InputTokens,
                request.Usage.OutputTokens,
                request.Usage.TotalTokens);
        var canonical = new CanonicalTaskGenerationResultV1(
            request.ResultSchemaVersion,
            request.Outcome,
            request.ResultCode,
            request.ErrorCode,
            request.RuntimeModelId!,
            request.PromptTemplateVersion!,
            request.PublicOutput,
            request.FinishReason,
            usage,
            request.FailedRole,
            request.GenerationModel);
        var publicOutputHash = request.PublicOutput is null ? null : HashText(request.PublicOutput);
        return new CanonicalTaskResult(
            request.Outcome,
            request.ResultCode,
            request.ErrorCode,
            request.RuntimeModelId,
            request.PromptTemplateVersion,
            request.PublicOutput,
            publicOutputHash,
            request.FinishReason,
            usage,
            Hash(canonical));
    }

    private static bool IsCode(string? value) => value is not null && value.Length is >= 1 and <= 100
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static bool IsModelId(string? value) => value is not null
        && value.Length is >= 1 and <= 200
        && !value.Any(char.IsControl);

    private static bool IsValidUsage(WorkerTaskUsageV1 usage) => usage.InputTokens >= 0
        && usage.OutputTokens >= 0
        && usage.TotalTokens >= 0
        && (long)usage.InputTokens + usage.OutputTokens == usage.TotalTokens;

    private static string Hash<T>(T result)
    {
        var json = JsonSerializer.Serialize(result, JsonOptions);
        return HashText(json);
    }

    private static string HashText(string value) =>
        $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()}";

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
            attempt.LeaseExpiresAt ?? throw new TaskAttemptConflictException("The running Attempt has no Lease."),
            task.Type,
            task.Objective,
            JsonSerializer.Deserialize<string[]>(task.AcceptanceCriteriaJson, JsonOptions)
                ?? throw new TaskAttemptConflictException("The Task acceptance criteria are invalid."),
            run.ReasoningMode));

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

    private sealed record CanonicalTaskGenerationResultV1(
        [property: JsonPropertyName("result_schema_version")] string ResultSchemaVersion,
        [property: JsonPropertyName("outcome")] string Outcome,
        [property: JsonPropertyName("result_code")] string? ResultCode,
        [property: JsonPropertyName("error_code")] string? ErrorCode,
        [property: JsonPropertyName("runtime_model_id")] string RuntimeModelId,
        [property: JsonPropertyName("prompt_template_version")] string PromptTemplateVersion,
        [property: JsonPropertyName("public_output")] string? PublicOutput,
        [property: JsonPropertyName("finish_reason")] string? FinishReason,
        [property: JsonPropertyName("usage")] CanonicalTaskUsageV1? Usage,
        [property: JsonPropertyName("failed_role"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FailedRole,
        [property: JsonPropertyName("generation_model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GenerationModelV1? GenerationModel);

    private sealed record CanonicalTaskUsageV1(
        [property: JsonPropertyName("input_tokens")] int InputTokens,
        [property: JsonPropertyName("output_tokens")] int OutputTokens,
        [property: JsonPropertyName("total_tokens")] int TotalTokens);

    private sealed record CanonicalTaskResult(
        string Outcome,
        string? ResultCode,
        string? ErrorCode,
        string? RuntimeModelId,
        string? PromptTemplateVersion,
        string? PublicOutput,
        string? PublicOutputHash,
        string? FinishReason,
        CanonicalTaskUsageV1? Usage,
        string CompletionHash);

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
